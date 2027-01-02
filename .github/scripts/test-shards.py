#!/usr/bin/env python3
"""Plan, run and independently verify a deterministic test-class shard.

Uses the built MTP/TUnit executable's JSON discovery, not hardcoded test names
or an OR tree filter. UIDs are local to a discovery; across runners only the
unique (className, displayName) key is compared. TRX is the execution proof.
"""
import argparse
import collections
import hashlib
import json
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

SCHEMA = 1
TRX_NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
ROOT = pathlib.Path.cwd()


class ValidationError(RuntimeError):
    pass


def require(condition, message):
    if not condition:
        raise ValidationError(message)


def json_read(path):
    with path.open(encoding="utf-8-sig") as stream:
        return json.load(stream)


def json_write(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
                    encoding="utf-8")


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def exact_source(expected):
    require(re.fullmatch(r"[0-9a-f]{40}", expected) is not None, "Invalid source SHA")
    actual = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    require(actual == expected, "Checkout differs from the resolved build SHA")


def validated_rows(rows):
    """A row is a locally discovered UID and its cross-runner canonical key."""
    require(isinstance(rows, list) and rows, "Discovery has no tests")
    by_key, by_uid = {}, set()
    for row in rows:
        require(isinstance(row, dict), "Invalid discovery row")
        cls, name, uid = row.get("class"), row.get("name"), row.get("uid")
        require(all(isinstance(v, str) and v and not any(ord(c) < 32 for c in v)
                    for v in (cls, name, uid)), "Empty or invalid discovery identity")
        key = (cls, name)
        require(key not in by_key, "Duplicate canonical class/test identity")
        require(uid not in by_uid, "Duplicate local discovery UID")
        by_key[key] = uid
        by_uid.add(uid)
    return by_key


def rows_for(keys, local):
    return [{"class": cls, "name": name, "uid": local[(cls, name)]}
            for cls, name in sorted(keys)]


def discover(runner, env, uids=None):
    args = ["dotnet", str(runner), "--list-tests", "json", "--ansi", "off",
            "--progress", "off"]
    if uids is not None:
        require(len(uids) > 0, "Empty UID selector")
        # MTP accepts a sequence of arguments, not a comma/semicolon string.
        args += ["--filter-uid", *uids]
    result = subprocess.run(args, env=env, capture_output=True, text=True,
                            encoding="utf-8")
    require(result.returncode == 0, f"Test discovery exited {result.returncode}")
    doc = json.loads(result.stdout)
    require(doc.get("schemaVersion") == SCHEMA and isinstance(doc.get("tests"), list),
            "Unsupported MTP discovery schema")
    rows = []
    for test in doc["tests"]:
        require(isinstance(test, dict) and isinstance(test.get("type"), dict),
                "Missing discovered test type")
        identity = test["type"]
        ns, kind = identity.get("namespace"), identity.get("typeName")
        require(isinstance(ns, str) and isinstance(kind, str) and bool(kind),
                "Missing discovered class identity")
        cls = f"{ns}.{kind}" if ns else kind
        rows.append({"class": cls, "name": test.get("displayName"), "uid": test.get("uid")})
    return validated_rows(rows)


def weights_load(path):
    content = json_read(path)
    require(content.get("schemaVersion") == SCHEMA, "Unsupported historical weights schema")
    default = content.get("defaultMsPerTest")
    weights = content.get("classes")
    require(type(default) is int and default > 0 and isinstance(weights, dict),
            "Invalid historical weights")
    for cls, stat in weights.items():
        require(isinstance(cls, str) and cls and isinstance(stat, dict)
                and type(stat.get("count")) is int and stat["count"] > 0
                and type(stat.get("durationMs")) is int and stat["durationMs"] >= 0,
                "Invalid historical class weight")
    return weights, default


def partition(keys, shard_count, weights, default):
    """Keep a complete test class in one process. LPT with stable tie breaks."""
    require(shard_count > 0, "Invalid shard count")
    classes = collections.defaultdict(list)
    for key in keys:
        classes[key[0]].append(key)
    require(len(classes) >= shard_count, "Fewer test classes than shards")

    def estimate(cls):
        count = len(classes[cls])
        previous = weights.get(cls)
        if previous is None:
            return default * count
        # Allow tests to be added/removed; never drop a previously unknown class.
        return max(count, (previous["durationMs"] * count + previous["count"] - 1)
                   // previous["count"])

    shards = [set() for _ in range(shard_count)]
    totals = [0] * shard_count
    for cls in sorted(classes, key=lambda name: (-estimate(name), name)):
        target = min(range(shard_count), key=lambda index: (totals[index], index))
        shards[target].update(classes[cls])
        totals[target] += estimate(cls)
    require(all(shards) and set().union(*shards) == set(keys)
            and sum(map(len, shards)) == len(keys), "Incomplete or duplicate partition")
    return shards, totals


def validate_trx(path, expected):
    require(path.is_file(), "Missing TRX")
    doc = ET.parse(path).getroot()
    require(doc.tag == f"{{{TRX_NS['t']}}}TestRun", "Unexpected TRX schema")
    definitions = doc.findall("t:TestDefinitions/t:UnitTest", TRX_NS)
    results = doc.findall("t:Results/t:UnitTestResult", TRX_NS)
    count = len(expected)
    require(count > 0 and len(definitions) == count and len(results) == count,
            "TRX definition/result count differs from the assigned tests")

    definition_classes = {}
    for definition in definitions:
        item_id = definition.get("id")
        method = definition.find("t:TestMethod", TRX_NS)
        require(item_id and item_id not in definition_classes and method is not None
                and method.get("className"), "Missing or duplicate TRX test definition")
        definition_classes[item_id] = method.get("className")

    observed, observed_ids = set(), set()
    for result in results:
        item_id, name = result.get("testId"), result.get("testName")
        require(item_id in definition_classes and item_id not in observed_ids and name,
                "Missing or duplicate TRX execution identity")
        key = (definition_classes[item_id], name)
        require(key in expected and key not in observed, "Unexpected or duplicate TRX test")
        require(result.get("outcome") == "Passed", "At least one TRX test did not pass")
        observed.add(key)
        observed_ids.add(item_id)
    require(observed == expected and observed_ids == set(definition_classes),
            "Assigned tests were not executed exactly once")

    counters = doc.find("t:ResultSummary/t:Counters", TRX_NS)
    require(counters is not None, "Missing TRX counters")
    for name in ("total", "executed", "passed"):
        require(counters.get(name) == str(count), f"TRX {name} differs from assigned count")
    for name in ("failed", "error", "timeout", "aborted", "inconclusive",
                 "passedButRunAborted", "notRunnable", "notExecuted", "disconnected",
                 "completed", "inProgress", "pending"):
        require(counters.get(name) == "0", f"Nonzero or missing TRX counter: {name}")
    return count


def isolated_environment(tmp):
    # Dedicated hosted runner, and do not inherit production/optional
    # provider/Edge/PG connection switches. Do NOT set SkipExternal globally:
    # existing local sample-plugin tests must still exercise their own fixtures.
    env = {k: v for k, v in os.environ.items()
           if not (k.upper().startswith(("OPENLIST_", "ASPNETCORE_", "KESTREL__",
                                         "CONNECTIONSTRINGS__"))
                   or re.match(r"^PG[A-Z_]", k.upper())
                   or k.upper() in {"DOTNET_URLS", "HTTP_PORTS", "HTTPS_PORTS", "URLS"})}
    for name in ("TMPDIR", "TEMP", "TMP"):
        env[name] = str(tmp)
    return env


def run_shard(args):
    exact_source(args.sha)
    require(1 <= args.shard <= args.shards and args.version, "Invalid shard metadata")
    runner = pathlib.Path(args.runner).resolve()
    require(runner.is_file() and runner.is_relative_to(ROOT.resolve()), "Missing test runner")
    weights_path = pathlib.Path(args.weights)
    weights, default = weights_load(weights_path)
    artifact = pathlib.Path(args.artifact).resolve()
    artifact.mkdir(parents=True, exist_ok=False)
    results_dir = artifact / "results"
    results_dir.mkdir()
    manifest_path = artifact / "manifest.json"
    manifest = {"schemaVersion": SCHEMA, "sourceSha": args.sha, "version": args.version,
                "shard": args.shard, "shards": args.shards,
                "weightsSha256": sha256(weights_path), "phase": "starting"}
    json_write(manifest_path, manifest)
    with tempfile.TemporaryDirectory(prefix=f"openlist-shard-{args.shard}-",
                                     dir=os.environ.get("RUNNER_TEMP")) as tmp:
        env = isolated_environment(pathlib.Path(tmp))
        all_tests = discover(runner, env)
        assigned, totals = partition(all_tests, args.shards, weights, default)
        selected = assigned[args.shard - 1]
        manifest.update({"all": rows_for(all_tests, all_tests),
                         "selected": rows_for(selected, all_tests),
                         "estimatedMs": totals[args.shard - 1], "phase": "planned"})
        json_write(manifest_path, manifest)
        uids = [all_tests[key] for key in sorted(selected)]
        filtered = discover(runner, env, uids)
        require(filtered == {key: all_tests[key] for key in selected},
                "Actual UID-filtered discovery differs from expected shard")
        manifest.update({"filtered": rows_for(filtered, filtered), "phase": "filter-verified"})
        json_write(manifest_path, manifest)
        print(f"Shard {args.shard}/{args.shards}: {len(selected)} tests in "
              f"{len({key[0] for key in selected})} classes; full discovery {len(all_tests)}")
        filename = f"shard-{args.shard}.trx"
        command = ["dotnet", str(runner), "--maximum-parallel-tests", "1",
                   "--minimum-expected-tests", str(len(selected)), "--zero-tests-policy", "strict",
                   "--report-trx", "--report-trx-filename", filename,
                   "--results-directory", str(results_dir), "--filter-uid", *uids]
        completed = subprocess.run(command, env=env)
        manifest.update({"exitCode": completed.returncode, "phase": "executed"})
        json_write(manifest_path, manifest)
        require(completed.returncode == 0, f"Test process exited {completed.returncode}")
        require(list(results_dir.glob("*.trx")) == [results_dir / filename],
                "Expected precisely one shard TRX")
        passed = validate_trx(results_dir / filename, selected)
        manifest.update({"phase": "passed", "passed": passed})
        json_write(manifest_path, manifest)
        print(f"Shard {args.shard}: actual {passed}/{len(selected)} passed; no extras or skips")


def verify(args):
    exact_source(args.sha)
    weights_path = pathlib.Path(args.weights)
    weights, default = weights_load(weights_path)
    expected_weights_hash = sha256(weights_path)
    artifacts = pathlib.Path(args.artifacts)
    names = {f"backend-test-shard-{index}" for index in range(1, args.shards + 1)}
    require(artifacts.is_dir() and {p.name for p in artifacts.iterdir()} == names,
            "Missing or unexpected shard artifact")
    common, plan, union = None, None, set()
    for index in range(1, args.shards + 1):
        directory = artifacts / f"backend-test-shard-{index}"
        manifest = json_read(directory / "manifest.json")
        require(manifest.get("schemaVersion") == SCHEMA
                and manifest.get("sourceSha") == args.sha
                and manifest.get("version") == args.version
                and manifest.get("weightsSha256") == expected_weights_hash
                and manifest.get("shards") == args.shards
                and manifest.get("shard") == index
                and manifest.get("phase") == "passed" and manifest.get("exitCode") == 0,
                "Shard metadata or execution gate mismatch")
        discovery = validated_rows(manifest.get("all"))
        canonical = set(discovery)
        if common is None:
            common = canonical
            plan, _ = partition(common, args.shards, weights, default)
        require(canonical == common, "Runners discovered different canonical tests")
        selected = validated_rows(manifest.get("selected"))
        filtered = validated_rows(manifest.get("filtered"))
        require(set(selected) == plan[index - 1] and selected == filtered
                and all(discovery.get(key) == uid for key, uid in selected.items()),
                "Shard selected or filtered tests differ from its local discovery/assignment")
        require(not union.intersection(selected), "Duplicate test between shards")
        union.update(selected)
        result_dir = directory / "results"
        trx = result_dir / f"shard-{index}.trx"
        require(list(result_dir.glob("*.trx")) == [trx], "Missing or extra shard TRX")
        passed = validate_trx(trx, set(selected))
        require(manifest.get("passed") == passed, "Shard result manifest mismatch")
        print(f"Verified shard {index}: {passed} exact passed")
    require(common and union == common, "Aggregate discovered/executed coverage incomplete")
    print(f"Verified full coverage: {len(common)} tests passed exactly once across {args.shards} runners")


def selftest():
    """No product execution: validate duplicate detection, partition and TRX guards."""
    def rejects(action):
        try:
            action()
        except ValidationError:
            return
        raise AssertionError("Validator accepted invalid evidence")

    rows = [{"class": "Example.A", "name": "Same", "uid": "local-1"},
            {"class": "Example.A", "name": "Other", "uid": "local-2"},
            {"class": "Example.B", "name": "Same", "uid": "local-3"},
            {"class": "Example.New", "name": "Fresh", "uid": "local-4"}]
    local = validated_rows(rows)
    shards, _ = partition(local, 3, {"Example.A": {"count": 2, "durationMs": 10000}}, 1000)
    assert len(local) == 4 and sum(map(len, shards)) == 4
    assert any({("Example.A", "Same"), ("Example.A", "Other")} <= shard for shard in shards)
    assert set().union(*shards) == set(local)
    rejects(lambda: validated_rows(rows + [dict(rows[0], uid="other")]))
    rejects(lambda: validated_rows(rows + [dict(rows[0], name="new")]))
    rejects(lambda: validated_rows([]))

    ns = TRX_NS["t"]
    def q(tag): return f"{{{ns}}}{tag}"
    expected = {("Example.A", "Same"), ("Example.B", "Same")}
    with tempfile.TemporaryDirectory() as tmp:
        trx = pathlib.Path(tmp) / "sample.trx"
        root = ET.Element(q("TestRun"))
        defs = ET.SubElement(root, q("TestDefinitions"))
        results = ET.SubElement(root, q("Results"))
        for index, (cls, name) in enumerate(sorted(expected)):
            ident = str(index)
            definition = ET.SubElement(defs, q("UnitTest"), id=ident)
            ET.SubElement(definition, q("TestMethod"), className=cls)
            ET.SubElement(results, q("UnitTestResult"), testId=ident, testName=name,
                          outcome="Passed")
        summary = ET.SubElement(root, q("ResultSummary"))
        counters = {name: "0" for name in
                    ("failed", "error", "timeout", "aborted", "inconclusive",
                     "passedButRunAborted", "notRunnable", "notExecuted", "disconnected",
                     "completed", "inProgress", "pending")}
        counters.update(total="2", executed="2", passed="2")
        ET.SubElement(summary, q("Counters"), counters)
        def write(): ET.ElementTree(root).write(trx, encoding="utf-8", xml_declaration=True)
        write()
        assert validate_trx(trx, expected) == 2
        item = results[0]
        item.set("outcome", "NotExecuted")
        write()
        rejects(lambda: validate_trx(trx, expected))
        item.set("outcome", "Passed")
        item.set("testId", "1")
        write()
        rejects(lambda: validate_trx(trx, expected))
        item.set("testId", "0")
        results.remove(item)
        write()
        rejects(lambda: validate_trx(trx, expected))
    print("Shard validator synthetic self-test passed")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("run", "verify"):
        command = commands.add_parser(name)
        command.add_argument("--sha", required=True)
        command.add_argument("--version", required=True)
        command.add_argument("--weights", required=True)
        command.add_argument("--shards", type=int, required=True)
        if name == "run":
            command.add_argument("--shard", type=int, required=True)
            command.add_argument("--runner", required=True)
            command.add_argument("--artifact", required=True)
        else:
            command.add_argument("--artifacts", required=True)
    commands.add_parser("selftest")
    args = parser.parse_args()
    try:
        if args.command == "run":
            run_shard(args)
        elif args.command == "verify":
            verify(args)
        else:
            selftest()
        return 0
    except (ValidationError, ValueError, OSError, ET.ParseError) as error:
        # Do not echo captured test stdout or data from failed discovery/TRX.
        print(f"Shard validation failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
