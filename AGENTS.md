# OpenList.Net — Agent Instructions

## Release 规则

- **每次发布版本都要补充修改说明**：打 `v*` tag（或做 `chore(release): x.y.z` 提交）前，先在 `CHANGELOG.md` 顶部为对应版本补一条中文条目（`## [x.y.z] - YYYY-MM-DD`，按「新增 / 变更 / 修复 / 移除」分组，写清用户可见的改动与影响范围），并在 GitHub Release 说明中带上这份修改说明。没有更新 `CHANGELOG.md` 的版本不算发布完成。
- **用脚本自动生成**：`node scripts/release-notes.mjs <version> --push` 会按 Conventional Commits 汇总上一个 `v*` tag 到 HEAD 的提交，生成修改说明写入 `CHANGELOG.md` 顶部、提交 `chore(release): <version>`、创建附注 tag `v<version>` 并推送分支与 tag（触发 `release.yml`）。只要预览或只写文件可分别省略 `--push` / 用 `--write`；已有条目需覆盖时加 `--force`；`--from <tag>` 指定基准，`--date YYYY-MM-DD` 指定条目日期。提交信息请沿用 `feat:` / `fix:` / `refactor:` 等 Conventional Commits 前缀，`docs:` / `chore:` / `ci:` / `test:` / `style:` 不会进修改说明。
- **发布流水线校验**：`release.yml` 的 `build-test` 会用 `node scripts/release-notes.mjs extract <semver>` 校验 tag 指向的 `CHANGELOG.md` 确有条目（缺失即失败）；`release` 作业用同一脚本 + `.github/release-body.md` 模板组装 Release 正文（含「修改说明」）。

## Build & Test

- **Build**: `dotnet build` — from Git Bash on Windows, `dotnet restore` (and therefore a bare `dotnet build`) dies with `Value cannot be null. (Parameter 'path1')`. That is **not** a broken NuGet config: `XPlatMachineWideSetting` reads `%ProgramFiles(x86)%` and the Git-Bash env does not carry it. Prefix the command with `env "ProgramFiles(x86)=C:\\Program Files (x86)"` (a plain `export` cannot set a name containing parentheses); `--no-restore` also works when `obj/project.assets.json` is current. See `docs/unified-media-product-plan.md` §51.3. Two more traps when a package has to be **fetched** (not just resolved from the cache): (a) `LOCALAPPDATA` is also missing from the Git-Bash env, and NuGet throws the same `Value cannot be null (path1)` from its HTTP-cache path — add `LOCALAPPDATA="C://Users//<user>//AppData//Local"` to the same `env` prefix; (b) `https://api.nuget.org/v3/index.json` answers `302` to `https://nuget.azure.cn` and `dotnet` does not follow it, so restore reports `NU1301 无法加载源`; put that mirror in a throwaway config and pass `--configfile` (do not commit a mirror-only `NuGet.config` — CI reaches nuget.org directly).
- **Run**: `dotnet run --project src/OpenList.Server` (listens `http://0.0.0.0:5244` by default)
- **Test**: `dotnet test` — uses **TUnit** (not NUnit), async convention: `await Assert.That(actual).Is(expected)`. On this Windows box the MTP bridge sometimes reports `运行了零个测试` (exit code 5) even right after a clean build; run the host directly instead: `dotnet tests/OpenList.Tests/bin/Debug/net10.0/OpenList.Tests.dll` (673 tests as of 2026-11-30, ~4 min).
- **Lint**: `dotnet format`
- **Cake build** (file-based `Cake.Sdk` script, `build/build.cs`): `dotnet run build/build.cs -- --target=<Task>` (e.g. `--target=CI`, `--target=Publish --semver=1.2.3`). `Cake.Sdk` is pinned via `global.json` → `msbuild-sdks`. See `build/build.cs` for all targets/args.
  - **Publish variants** via `--app=`: `server` (default — headless server, `app/` + `cli/`) and `desktop` (`--app=desktop --rid=<rid>` — the bundle root holds `OpenList.Desktop`, `OpenList.Server`, `openlist`, plus the shared runtime folders `host/` + `shared/`; settings go to `config/appsettings.json`). Bundle names: `openlist-net[-desktop]-<rid>[-semver]`. Without `--rid` the bundle is portable framework-dependent (`dotnet X.dll`, host runtime); with `--rid` every exe is a RID-specific **framework-dependent single-file** publish (assemblies + native libs inside the exe) and the runtime ships **once** as a real .NET install layout — `host/` and `shared/` sitting **directly in the bundle root**, with no `framework/` wrapper folder — which the apphosts find through `AppHostDotNetSearch=AppRelative` + `AppHostRelativeDotNet` (`.` for all three desktop-bundle exes, `..` for `app/`, `cli/`). No `.pdb` is published at all: `DebugType=none` covers our assemblies and the `StripPdbsFromPublish` target in `Directory.Build.props` drops native package symbols (`libSkiaSharp.pdb` 84 MB, `libHarfBuzzSharp.pdb` 20 MB) from `ResolvedFileToPublish`. The server also reads `<exe>/config/appsettings.json` when present (that is where the bundled copy lives). `--target=Runtime --rid=<rid> --dest=<dir>` stages just `host/` + `shared/` into `<dir>` (CI passes the bundle root per matrix leg, so `BuildRuntimeRoot` only clears those two subfolders and never the directory itself); the pack→install-layout mapping lives only in `build/build.cs`. Because a flat directory can hold only one `SkiaSharp.dll`, the SkiaSharp family is pinned to one patch version for the whole solution (`Directory.Packages.props`).
- **Dev server** (with frontend proxy): `dotnet run` in server + `pnpm dev` in `frontend/`
- **Vue frontend** (`frontend/`): `pnpm dev` (proxies `/api`, `/d`, `/p`, `/ad`, `/ap`, `/ae` to `DEV_PROXY_TARGET`, default `http://localhost:5244`). **Trap**: vite's `root` is `src/`, so the dev URL space *is* the source tree — `src/api/config.ts` is served at `/api/config.ts`, which collides with the `/api` proxy prefix. Every proxy entry therefore carries `bypass: serveFromSource` (returns the URL unchanged when the path really exists under `src/`, i.e. hand it back to vite); without it the browser gets index.html for module requests and every page dies with `Failed to load module script ... MIME type of "text/html"`. Any *new* proxy prefix must not shadow a top-level folder of `src/`, or must get the same bypass. `pnpm typecheck | test | build` as usual. Note: vite's dep re-optimization can trip the sandbox's bulk-delete guard on `node_modules/.vite/deps_temp*`; if `pnpm dev` dies right after "optimized dependencies changed", remove that folder manually and restart.
- **Vue e2e acceptance** (Playwright, real backend): the whole A–H suite is orchestrated by `frontend/scripts/run-regression.sh` (19 rounds, one isolated DB/backend/fixture each; `phone` and `playlist-queue` run last and need Microsoft Edge + a built SPA (`frontend/index.html`); `bash frontend/scripts/run-regression.sh [round...]`). On Windows the suite needs a few things the Git-Bash PATH does not carry: `dotnet` and `node` (`/c/Program Files/dotnet`, `/c/Program Files/nodejs`), and a `python`/`ffmpeg` pair from a local venv — `python -m venv .e2e/venv && .e2e/venv/Scripts/python.exe -m pip install openpyxl python-docx Pillow imageio-ffmpeg`, then copy `imageio_ffmpeg.get_ffmpeg_exe()` to `.e2e/bin/ffmpeg.exe` and prepend that dir to PATH. Also pick `PORT=` away from ports held by `alg.exe` (ICS/hotspot binds e.g. `192.168.137.1:5055`) — both traps are documented in `docs/unified-media-product-plan.md` §51.1/§51.2. Fixtures are generated by `frontend/scripts/fixtures/gen_fixtures.py` (+ `setup.mjs` for mounts/libraries) — nothing is assumed to pre-exist on disk. Individual scripts: `verify-common.mjs` (auth/guards, all 12 admin pages, About values compared against `GET /api/admin/system/info` rather than hard-coded, dark theme — A/E/F/G), `verify-preview.mjs` (archive tree/inner preview, `.url`, xlsx sheets, docx render, asciinema, 18), `verify-media.mjs` (browse grid `/media/library` / detail / embedded player / progress + 媒体首页 `/media` 的聚合 section、section「查看全部」下钻（`state=in-progress` / `sort=created` / `state=favorite`）与「媒体库页不含聚合条」守卫, 39; needs a scanned `E2E Movies` library — see §27), `verify-media-manage.mjs` (create library / scan running→completed via API polling / history / edit / delete, 20; self-mounts `/e2e`; note `storage/create`'s `addition` is a JSON **string**), `verify-media-dimensions.mjs` (persons/studios/series/taste (+ its `?days=` window)/playlists/subtitles + per-person avatar & taxonomy deep-link titles, 56; self-mounts `.e2e/dim-fixture` and writes a 1×1 PNG for the `<thumb>` fixture — assert `naturalWidth > 0`, not just "an img exists"), `verify-messenger.mjs` (inbox: admin sends to a specific user, recipient badge/inbox/mark-read, cross-user write rejected with 404, 33; self-creates user `carol` and clears both inboxes), `verify-backup.mjs` (backup/restore: plaintext + encrypted export (the script really decrypts a field with `crypto-js`), wrong-password leaves the server untouched, delete→restore round-trip brings back a user (disabled) and a mount, second import is idempotent, self-lockout file is refused, 39; self-creates a probe user + mount), `verify-dashboard.mjs` (dashboard: 6 metric cards / per-library metadata health / driver+genre bars / system rows, all asserted against API-derived numbers, 40; owns `/e2e` mount from `FIXTURE=` and stages a user+share so counts aren't default values), `verify-scrape.mjs` (whole-library scrape button: status contract / button states / 400 passthrough / running-state UI via `page.route`, 39; self-creates `G:/Share/ol-v2-scrape` — real scraping can't run offline since the TMDB base URL is hard-coded, see §33), `verify-playlist-queue.mjs` (playlist 「播放全部」/ 上一集下一集 / ended 自动连播 / 播完收尾 / 观看会话落库与口味页「最近观看」/ 切 zh 后同一套控件, 36; fixture 由 canvas+MediaRecorder 现录 1.2s webm，不依赖 python), `verify-torrent.mjs` (bencode/SHA-1 torrent preview + `.torrent` drop, 15 — pass `EXPECT=` to the generated `expected.json`), `verify-preview-extra.mjs` (video360 via three.js + flash via Ruffle, 15; headless needs SwiftShader), `verify-editor.mjs` (CodeMirror editor, Ctrl+S writes to disk, non-UTF-8 read-only, 11), `verify-rename.mjs` (batch rename regex/sequence/find-replace, 12), `verify-phone-list.mjs` (手机端列表：390px 换成卡片行 / 1024px 回到表格 / 两侧都无横向溢出 / 勾选不透传打开 / 「更多」菜单 7 项 / 深色文字翻转, 13; needs a built SPA (`frontend/index.html`) + a mount, self-creates `/e2e-phone` from `MOUNT_ROOT=`; uses `channel: "msedge"` because this machine has no Playwright-managed Chromium — see §50), `verify-thumb.mjs` (/p?type=thumb: off→no `thumb` in `fs/list` → on→generated/hit/ETag → source change invalidates → txt 415 → w=9999 clamped to 1024 → embedded-cover mp3 200 / coverless 404 `no-cover` → PDF first page 200 + cache hit + truncated PDF 404 `pdf-invalid` → plain `/p` still the original bytes → table/grid/phone thumbnail slots, 33（脚本内共 35 处 `check`，其中 2 处是 ffmpeg/登录缺失时的前置守卫，成功轮只跑 33 条）; fixtures are made on the fly with ffmpeg and the PDF is a hand-built minimal one — plus a truncated PDF to prove failures are classified, and the script writes `thumb_ffmpeg_path` itself so the server uses the same binary — no PATH prepend needed for this round). `verify-webdav.mjs` (`/dav` 写路径, 30: OPTIONS/DAV 能力、匿名与错口令 401、PUT→GET→HEAD、PROPFIND Depth 0/1、MKCOL、MOVE、COPY（同目录改名 + 换目录）、LOCK/UNLOCK、DELETE 文件与递归目录、删不存在的路径回 404、最慢请求 < 5s 的防悬挂护栏；不开浏览器，纯 fetch + Basic 认证，自建 `/e2e-webdav` 挂载). `e2e-upload.mjs` (stream / form / chunked upload incl. skipped-chunk resume, 22 — set `BASE` to hit an already-running isolated backend instead of spawning one).

  Every `verify-*.mjs` pins the browser to `locale: "en-US"`: assertions are English strings, and since `lang/zh/` exists a Chinese-locale browser would otherwise render 中文 and every text selector would just time out. Keep that option when adding a script (and force `localStorage.lang` if a round must switch language).
  For the file browser run `verify-v2.mjs` (tree/grid/pager/filter/README, 18) *before* `verify-ops.mjs` (new file / clean empty dirs / decompress / share / package download / recursive move / offline download, 24) — the latter rebuilds its fixture. Both expect an **isolated** backend (`AdminPassword=...`, temp SQLite, own port, `DistDir=frontend`) with a `/e2e` mount; `MSYS_NO_PATHCONV=1` is required in Git Bash when passing `TARGET=/e2e` (the orchestrator already does this).
- **DB schema changes**: a new table/column means an EF migration — two of them, one per provider (`OPENLIST_DB_PROVIDER=sqlite dotnet ef migrations add <Name> --project src/OpenList.Migrations.Sqlite --startup-project src/OpenList.Server`, same for `postgres`). **Do not** add hand-written `CREATE TABLE`/`ALTER TABLE` to `DbInitializer.MigrateSchemaAsync`: the runtime schema comes from migrations, and databases created by `EnsureCreated` before migrations existed are brought onto the migration track by `LegacySchemaAdopter` (creates missing tables from the model, then stamps every migration id into `__EFMigrationsHistory`). Two traps documented in `docs/unified-media-product-plan.md` §44: a failed `MigrateAsync` on such a DB **leaves an empty `__EFMigrationsHistory` behind**, so "is the history table there?" is the wrong test — count applied migrations instead; and `ef migrations list` resolves the connection from the design-time factory (relative `data/data.db`, CWD-dependent), so never trust it as evidence about a specific database file — start the server against it and query the DB directly.
- **Desktop dev run**: `dotnet run --project src/OpenList.Desktop`. Desktop depends on the server at **build** time (a `ProjectReference` with `ReferenceOutputAssembly=false`), so building/running it auto-builds `OpenList.Server` first without pulling its dependencies into the desktop output. The target `ResolveOpenListServerCorePath` in `OpenList.Desktop.csproj` bakes the server's output assembly path into assembly metadata `OpenListServerPath`, which `OpenListCoreService.ResolveCorePath()` reads at runtime — so the core exe is located without guessing the TFM directory. Override via the `OPENLIST_SERVER_PATH` env var or the `CoreExePath` setting. In dev the core's working directory is likewise aligned to the server's build output (`bin/<Config>/<tfm>/`), so it reads that copy's `appsettings.json` and keeps its DB under `bin/<Config>/<tfm>/data/` — override with the `DataDir` setting.

## Project Layout

| Project | Purpose |
|---|---|
| `src/OpenList.Core` | Models, `DriverBase`, driver extension interfaces, service interfaces, **self-contained VFS** (`OpenList.Vfs`: `UPath`, `FileSystem`, `MountFileSystem`, `SubFileSystem`, `PhysicalFileSystem`, `MemoryFileSystem`). Depends only on ASP.NET abstractions |
| `src/OpenList.Drivers` | Storage driver implementations (`Local/`, `S3/`, `WebDAV/`, `FtpSftpSmb/`, `Cloud/`) |
| `src/OpenList.Infrastructure` | EF Core `DbContext`, service impls, JWT auth, `MountService`. References Core |
| `src/OpenList.Media.Domain` | 媒体域实体/枚举/DTO/服务接口（不依赖 EF，无实现）。引用 Core（仅 `Resp`/DTO 级类型） |
| `src/OpenList.Media` | 媒体域实现：服务、TMDB/code/OpenSubtitles 提供者、HTTP 端点、宿主后台任务（自动扫描 / 观看会话留存清理）；对外只暴露 `AddMediaModule()`/`MapMediaModule()` |
| `src/OpenList.Server` | ASP.NET entrypoint (`Program.cs`), `Endpoints/` (Minimal APIs), `Middleware/`, `Models/` (DTOs + `Resp<T>`) |
| `src/OpenList.Cli` | Ops CLI (`openlist`, System.CommandLine): `admin info/set/random`, `storage list/disable/delete`, `cancel2fa <user>`. Talks straight to the DB — the recovery path when the web layer is down. Bundled as `cli/` next to the server |
| `tests/OpenList.Tests` | TUnit tests for Core / Infrastructure / Media services（含媒体命名、番号、口味窗口、观看会话与缩略图缓存） |
| `frontend/` | **Vue 3 + TSX (`vue-jsx`) SPA，自研 UI 组件库（`src/ui/`）+ `vxe-table` + `echarts`**（2026-11-28 起已移除 Element Plus；表格引擎仍是 vxe，只把观感换成 shadcn 风格的皮，文件列表用自研 `UiTable`，见 `docs/unified-media-product-plan.md` §62）(pnpm, output written straight into `frontend/` — `index.html` + `assets/`, no `dist/` level, proxies `/api` to `localhost:5244` — this is the shipped frontend since M5). Build it before any bundling: `pnpm -C frontend install && pnpm -C frontend build`. **Vue version is pinned via `pnpm-workspace.yaml` → `overrides`** —— `vue-jsx` 是 prerelease、`vxe-table` 的 peer 范围也不覆盖它，不锁会静默装出第二份 `runtime-core`（组件渲染成空注释、`e.scope.on is not a function`，见 §21.3） |
| `src/OpenList.Desktop` | AvaloniaUI 12 desktop app (mirrors OpenList-Desktop): manages the OpenList core as a child process (`ASPNETCORE_URLS` overrides port), rclone WebDAV mounts, tray icon, live log viewer. No file-management UI (removed; fs API methods dropped from `OpenListApiClient`). Settings persisted to `%APPDATA%/OpenList.Desktop/settings.json` |

## Frontend Routing（history 模式，两个门面）

前端的 URL 是**真实路径**（`/media/library`、`/files?path=/a`），不是 `#/...`：

- `createWebHistory`（`frontend/src/router.ts`）。服务端 `Program.cs` 的 `MapFallback("{*path}")` 负责把未命中的路径回落到 `index.html` —— 静态资源中间件在路由**之前**，所以 `/assets/*` 不会被回落吞掉，而 `/media/history` 这类深链刷新可用。改动这块时两件事必须同时成立：SPA 回落存在、深链仍返回 200 + 外壳 HTML。
- 两棵**互相独立的树**，各自布局、各自守卫：
  - `/media/**` → `layouts/MediaLayout.tsx`（公开门面，默认落地页；游客默认可进，`media_guest_access` 可关）；
  - `/files/**` → `layouts/FilesLayout.tsx`（文件门面，默认要登录；`home_guest_access` 放开后游客只读）；
  - `/@login` `/@init`（blank）、`/@manage/**`（管理台外壳）。`/` 落 `/media`，未知路径也落 `/media`。
- 守卫语义（`utils/access.ts`，有单测）：`meta.requiresAuth` **优先于** `meta.guestSwitch`。`meta` 是父子合并的，`/media` 根上的 `media_guest_access` 会继承到每个子页；如果开关先判，游客就能进「想看 / 历史 / 播放列表 / 口味 / 任务中心」。加新页面时：按用户的数据写 `requiresAuth: true`，公开浏览页什么都别写。
- 兼容：老 hash 深链（`/#/media/item/1`）在 `router.ts` 里用 `replaceState` 就地改写；更老的文件深链（`/?path=/a`）由根路由重定向到 `/files?path=/a`。登录回跳参数自己编码一次（见 `loginRedirect`），否则 `?path=` 会被浏览器拆成第二个 query 参数。
- e2e 脚本一律用真实路径（`${BASE}/media/...`），不要再写 `#/`。

## API Patterns

- **Minimal APIs only** — all endpoints in `src/OpenList.Server/Endpoints/` as static extension methods (`MapAuthApi`, `MapFsApi`, etc.), registered in `Program.cs`; the media domain is the exception — its endpoints live in `src/OpenList.Media/Endpoints/` and mount via `app.MapMediaModule()`
- **camelCase JSON** (`JsonNamingPolicy.CamelCase`)
- All responses wrapped in `Resp<T>`:
  ```json
  { "code": 200, "message": "success", "data": ... }
  ```
- Object mapping done manually (DTO ↔ entity). **Mapster is NOT actually used** — the package is referenced but `MappingConfig.Configure()` is never called / no `.Adapt<>` usage. Do not rely on it.
- Health check: `GET /ping` → `"pong"`

## Endpoint Routes

| File | Route Group | Auth |
|---|---|---|
| `AuthEndpoints.cs` | `/api/auth` | Mixed |
| `AuthEndpoints.cs` (AuthnEndpoints) | `/api/authn` | Mixed (WebAuthn, implemented) |
| `FsEndpoints.cs` | `/api/fs` | Auth'd |
| `AdminEndpoints.cs` | `/api/admin` | Admin (`RequireRole("2")`) |
| `TaskEndpoints.cs` | `/api/task` | Auth'd |
| `MeEndpoints.cs` | `/api/me` | Auth'd |
| `PublicEndpoints.cs` | `/api/public` | Public |
| `SignEndpoints.cs` | `/d/`, `/p/` | Public (sign-verified) |
| `HealthEndpoints.cs` | `/ping` | Public |
| `S3Endpoints.cs` | `/s3` | Mixed |
| `WebDavEndpoints.cs` | `/dav` | Mixed |

## Built-in Accounts（单用户产品）

本项目已定位为**个人资源管理**：只保留一个内置管理员，不再有用户 CRUD、guest 账号、分享系统、站内信，
也**不再有角色 / 权限位 / BasePath 目录隔离**（2026-11-16 移除）。身份只有三种，全部由 `User.Id` 一个字段区分：

| 身份 | `Id` | 判定 | 能力 |
|---|---|---|---|
| 匿名访客 | `0` | 无 token / token 无效 | 只读浏览（受访客开关 + meta 隐藏/密码约束） |
| 内置管理员 | `> 0` | 持有有效 JWT | 全部（读、写、管理） |
| 系统内部身份 | `User.SystemUserId`（-1） | `User.System("indexer")` 等工厂 | 全部（扫描 / 刮削 / 索引用，不是真实账号） |

管理台保留一个「用户管理」页（`/@manage/users`）：只有**只读列表 + 编辑**两个能力
（`GET /admin/user/list` 返回 `UserPublic`，`POST /admin/user/update` 是部分更新）。
**新增 / 禁用 / 删除账号的入口刻意不渲染**（`Users.tsx` 顶部的 `SHOW_CREATE` / `SHOW_DISABLE`），
后端也刻意不提供 create / delete 端点 —— 放开界面前得先把端点补回来。

`User.IsAdmin()`、`CanSeeHides()`、`CanAccessWithoutPassword()` 现在都只是 `Id != 0` ——
**写操作只由「是否登录」决定**，隐藏与目录密码只约束匿名访客。

`DbInitializer.InitializeAsync` 只按 Go 的 `initAdmin` 建一个内置管理员。

| 账号 | 创建条件 | 密码 | 默认状态 |
|---|---|---|---|
| `admin`（或配置的 `AdminUsername`） | **库里没有任何账号** **且** 拿得到初始密码 | `AdminPassword` 配置值；devMode 下为 `admin` | 启用 |

**拿不到密码就不建管理员**，改由 Web 安装向导 `POST /api/public/init/setup` 在用户首次访问时创建 ——
对齐 Go 的 `initAdmin`：它在既无 `--dev` 又无 `OPENLIST_ADMIN_PASSWORD` 时直接 `return`。
这样部署后不会留下人人可猜的 `admin/admin`。`AdminPassword` 默认为**空字符串**，`appsettings.json`
里也是 `""`；要自动建号就显式配置它（`appsettings.json` 或 `OpenList__AdminPassword` 环境变量）。
`devMode`（= `app.Environment.IsDevelopment()`，对应 Go 的 `--dev`）用 `admin` 作密码，免去本地每次都走向导。

其余要点：

- 账号**没有删除接口、没有用户列表接口**（`GET /api/admin/user/list` 与 `IUserService.ListAsync` / `CreateAsync` 已删除），
  用户名/密码/禁用状态仍可改：网页端走用户菜单（`POST /api/me/update`），桌面端 / 客户端走 `POST /api/admin/user/reset_admin_password`。
- 安装向导走 `IUserService.CreateInitialAdminAsync`：库里已有账号时直接 400，避免向导被重复调用追加账号。
  `GET /api/public/init_status` 与 `ResetAdminPasswordAsync` 都用「按 Id 升序取第一条」定位那个唯一账号。
- 已存在的管理员永不被配置覆盖 —— 凭据以数据库为准（管理界面 / 桌面端 / CLI 改的密码不会被下次启动打回）。
- 忘记密码的三条恢复路径：`POST /api/admin/user/reset_admin_password`、桌面端设置页、`cli/openlist admin random`（直连数据库，Web 层起不来时唯一可用的）。
- 注意：本项目多数"匿名访问"路径用的是代码内构造的虚拟 Guest（`Id=0`，见 `SignEndpoints`）；新库不预置 guest 记录，老库残留的 `guest` 行不参与鉴权。
- **两个门面的游客准入由设置控制**（group 13「访问控制」）：`media_guest_access`（默认 `true`）、`home_guest_access`（默认 `false`）。
  后端在 `MediaEndpoints` / `FsEndpoints` 的**路由组上各挂一个 endpoint filter** 拦匿名请求（不是逐端点改 `AllowAnonymous`，
  那是启动期常量）；判定值来自单例 `IGuestAccessService`（3 秒 TTL，管理端保存设置后 `InvalidateCache()` 立即生效）。
  前端守卫读**同一组公开设置**（`utils/access.ts` 的 `guestBlocked`，路由 meta 用 `guestSwitch`），三处显隐（顶栏 / 抽屉 /
  登录页「以访客身份浏览」）也要同步 —— 只看后端会导致「入口在、点进去 401」。**改默认值等于改产品的准入语义**，要同步改
  `DbInitializer` 种子、`GuestAccessService.Snapshot.Default`、前端 `stores/settings.ts` 的兜底 三处。

## CLI (`src/OpenList.Cli`)

`openlist <command>`，System.CommandLine 解析；**不带子命令时转发启动 Web Server**（与 Go 裸跑一致）。

```
openlist admin info | set <password> | random
openlist storage list | info <id|mount-path> | enable <mount-path> | disable <mount-path> | delete <id> [--force]
openlist cancel2fa <username>
openlist doctor                  # 配置 / 数据库 / 迁移 / 管理员 / 存储 / 服务端 / 日志 / 端口 体检
openlist diagnostics [--output <zip>]  # 诊断包：report.json + 脱敏配置 + 最近日志
openlist version                 # CLI 与服务端版本
```

它直连数据库（`DbInitializer` + `OpenListDbContext`），**不经过 DI 容器也不挂载存储驱动** ——
运维只想改密码，却因某个需要网络可达的驱动挂载失败而命令失败是不可接受的。同理不复用
`StorageService`（它依赖 `MountService`，构造即挂载全部驱动）。发布为 bundle 下的 `cli/`。
`doctor` / `diagnostics` 是只读的（不建库、不迁移），`storage info` 与诊断包里的凭据字段都会脱敏。

## Driver System

- **Auto-discovery**: `MountService` scans assemblies starting with `"OpenList"` for `DriverBase` subclasses. Adding a driver = create a class in `OpenList.Drivers` — no manual registration.
- **Own VFS (`OpenList.Vfs`)**: All drivers extend the in-house `FileSystem`, mounted via `MountFileSystem` (no third-party VFS dependency). Extension interfaces: `IFileSystemLinkProvider`, `IFileSystemUploader`, `IFileSystemWithDetails`, `IFileSystemArchiveReader`, `IFileSystemArchiveDecompress`, `IFileSystemDirectUploader`.
- **Driver config schema is backend-driven**: drivers declare `DriverItemAttributes` via `ConfigItems`; `StorageService.BuildDriverInfo` splits them into `common` (generated) + `additional` (from `ConfigItems`) and the frontend renders the form from `GET /admin/driver/list`. Field names double as translation keys in `frontend/src/lang/en/drivers.json` — a mismatch shows raw untranslated keys in the UI.
- **Runtime context injection**: `MountService.LoadAsync` calls `driver.AttachRuntime(mountPath, additionSink)` **before** `InitAsync`, giving the driver a `MountPath` and an `IStorageAdditionSink`.
- **Addition write-back** (`IStorageAdditionSink` / `StorageAdditionSink`): mirror of Go `op.MustSaveDriverStorage`. Drivers call `DriverBase.SaveAdditionAsync(addition)` to persist runtime config changes (chiefly refreshed OAuth tokens) back to `x_storages.Addition`. Serialization uses the object's **runtime type** so `[JsonPropertyName]` snake_case keys round-trip with `DriverConfig.GetAddition<T>()`. The sink is a singleton that opens its own DI scope per write (scoped `OpenListDbContext`); it short-circuits when the JSON is unchanged to avoid write amplification.
- **`LoadAsync` semantics**: a driver that returns successfully but leaves `System == null` is **not mounted** (config still saves). `LoadAllAsync` catches per-storage init failures and continues (mirrors Go `op.initStorage`); without this, one broken storage killed app startup.
- **Cloud driver base** (`OpenList.Drivers/Cloud/`, mirrors Go `drivers/aliyundrive_open/{limiter,util}.go`):
  - `CloudDriverBase` — sets `IsCloudDriver => true`, exposes a shared `HttpClient` (`CloudHttpClient.Shared`: auto-decompress, 30 s connect timeout, infinite overall timeout, 64 conns/host — a process-level singleton because drivers are created by `Activator.CreateInstance` with no DI), plus `ConfigureRateLimit(rps)` / `WaitRateLimitAsync`. Its `RefreshAndPersistTokensAsync` does refresh → apply → persist, in that order (so a DB write failure doesn't leave the live instance on a stale token).
  - `RequestRateLimiter` — token bucket with capacity 1, matching Go `rate.NewLimiter(rate.Limit(rps), 1)`. `limit_rate` is a **float in requests/second** (`<= 0` = unlimited). Concurrent waits are serialized so bursts can't exceed the limit.
  - `OAuthTokenRefresher` — retry loop mirroring Go's `refreshToken()` (1 initial + 3 retries = 4 default `MaxAttempts`), `ForJsonEndpoint(...)` helper for the common "POST JSON → `{access_token, refresh_token}`" shape. Treats **HTTP 200 with an empty `access_token` as a failure** (services do this when the refresh token is dead; writing that empty token would brick the storage), doesn't retry on caller cancellation, and includes the last error message in the thrown exception.
  - `OAuthTokens` — `access_token` / `refresh_token` pair.
  - `CallbackLimiterRegistry` / `CallbackLimiterRegistration` / `CallbackPermit` (`CallbackConcurrencyLimiter.cs`, mirrors Go `drivers/aliyundrive_open/callback.go`) — process-level proxy-callback admission registry **shared by Aliyun user id**; effective limit is the min of live registrations (`<=0` normalized to 1). Permits are held for the **whole response-body lifetime**, not just headers; acquire waits up to 1 s then throws `CallbackCapacityException` (Go `errs.TemporaryCapacity`, maps to S3 SlowDown later). Registry entries are reclaimed once a user has no registrations and no active permits. AliyundriveOpen wires it via `AttachCallbackLimiter(userId)` immediately after `getDriveInfo` returns the user id (the call sits right behind the limiter-slot switch in `InitAsync`) and unregisters on Dispose.
  - `CallbackRangeReader` (`CallbackRangeReader.cs`) — ranged reader over the Aliyun callback URL. Retries **only** verified capacity rejections (HTTP 403 + `RequestDeniedByCallback` + `ExceedMaxConcurrency`, see `IsCapacityRejection`), 3 attempts with exponential backoff + jitter, then `CallbackCapacityException`. Accepts 206 / full-range 200 / `Content-Range` start match; slices locally (`SkipLimitStream`) when the server ignores Range. Other errors fail immediately with the callback URL redacted from the message. Tests inject a fake `HttpMessageHandler`; `AcquireTimeout`/`RetryBaseDelay` are internal seams.

## Key Quirks

- **Auth**: JWT Bearer with configurable secret; auto-generated as 32 hex chars (2×Guid) if empty in config. Frontend sends token without `"Bearer "` prefix (custom `OnMessageReceived` handler).
- **Database**: defaults to `sqlite` (`data/data.db`); also supports `postgres`/`postgresql`. Table prefix: `x_`. Init: `MigrateAsync()` → falls back to `EnsureCreatedAsync()`. Add design-time migrations via `OpenListDbContextFactory` (uses SQLite).
- **CORS**: `AllowAnyOrigin/Method/Header` + expose `Content-Range`/`Content-Disposition` headers. Uses built-in `app.UseCors()` (NOT a custom middleware).
- **Rate limiters**: byte-level token bucket (mirrors Go `rate.Limiter` + `stream`). `RateLimiter` (per-limiter, `<=0` = unlimited, initial bucket full, token debt allowed), `RateLimitManager` (singleton holding client/server × download/upload limiters, refreshed from settings table), `RateLimitMiddleware` (wraps download/upload routes' response/request streams), `MaxAllowedMiddleware` (global concurrency gate when `MaxConnections > 0`). Middleware order: ErrorHandling → RequestLog → static → CORS → auth → MaxAllowed → RateLimit(download) → RateLimit(upload).
- **Request logging**: Serilog configured in `Program.cs` — console sink always on; file sink with `Log.MaxSize/MaxBackups/MaxAge` (Go lumberjack-style rotation) when `Log.Enable`. `RequestLogMiddleware` filters per `Log.Filter` (Enable + CIDR/path/method rules; path prefix when starts with `/`, else contains; all conditions ANDed).
- **Error handling**: `ErrorHandlingMiddleware` (outermost) converts unhandled exceptions to `Resp<T>` JSON — 500 "internal server error", `BadHttpRequestException` → 400. Mirrors Go `gin.Recovery`.
- **Config validation**: `AppConfiguration.Validate()` runs at startup and throws on invalid db type / HTTP·HTTPS port / MaxConnections / search_index backend / log params.
- **Swagger**: at `/swagger` + Scalar at `/scalar` (both Development only; Scalar points at `/swagger/v1/swagger.json`).
- **FTP/SFTP servers**: hosted services, disabled by default (`FTP.Enable`/`SFTP.Enable` in config).
  SFTP is real (not a stub): `Microsoft.DevTunnels.Ssh` handles the SSH transport + password auth,
  `JustSFTP.Server` speaks SFTP v3, and every session maps onto the VFS root (单用户产品没有 BasePath)
  (same `FileAccessService` gates as `/api/fs`). The host key is persisted to `sftp_host_key` next to the
  database file (PKCS#8 PEM, mode 600 on Unix), so the client-trusted fingerprint survives restarts —
  delete that file to rotate, and the startup log prints the OpenSSH-style `SHA256:` fingerprint.
  A corrupt key file is reported and regenerated. Only password auth is supported.
- **Kestrel body limit**: 10 GB (for WebDAV uploads).
- **SPA fallback**: serves `index.html` from `DistDir` (`../../frontend` by default — the build writes the SPA into
  `frontend/` itself, so there is no `dist/` level).
- **Environment variables**: use `OpenList__` prefix (e.g. `OpenList__Database__Type=postgres`).

## Not Yet Implemented (from Go reference)

### Stubbed (route exists, returns 501 "not implemented")

- `/api/fs/torrent/*` — **部分实现**：`POST /parse`（base64 bencode 解析）、`POST /upload_parse`（multipart `torrent` 字段）、`POST /rapid_upload`（从种子提取 CAS 信息尝试秒传，驱动不支持时降级为 501）由 `TorrentEndpoints` + `ITorrentService` 实现；`POST /generate` 与旧名 `/list`、`/info`、`/add`、`/cancel` 仍是 501 stub。**没有集成 BitTorrent 下载引擎**——「解析 / 秒传」与「下载」是两件事。
- `IFileSystemDirectUploader` / `IFileSystemWithDetails` — driver extension interfaces still unimplemented by any driver.
- `/debug/pprof/*` — Go's pprof surface has no .NET equivalent (DebugEndpoints registers `/debug/{gc,hide_privacy,path}` only).

> **SSO / WebAuthn / LDAP are NOT stubs anymore** — implemented: `/api/auth/sso`, `/sso_callback`, `/get_sso_id`, `/sso_get_token` (via `ISsoService`; 403 when disabled), `/api/authn/webauthn_{begin,finish}_{login,registration}` + `/delete_authn` + `/getcredentials` (via `IWebAuthnService`; 403 when disabled), `/api/auth/login/ldap` (via `JwtService.LoginLdapAsync`; 501 when LDAP unconfigured). **单用户产品下 LDAP / SSO 只做认证、不再自动开通账号**：目录/LDAP 用户必须已有同名本地账号，SSO 身份必须已通过 `sso_id` 绑定（未绑定回调返回 404），相关 `ldap_default_*` / `sso_auto_register` / `sso_default_*` 设置项已删除并会在启动时从老库清理。

### Completely missing (no route registered)

**Sharing system + 站内信**：**已整体移除**（单用户个人资源管理定位，2026-11-16）。
`/api/share/*`、`/sd/*`、`/sad/*`、`/api/me/message/*`、`/api/admin/message/*` 均不再注册；
`ShareEndpoints` / `ShareDownloadEndpoints` / `SharingService` / `MessageService` / `BroadcastService` 与对应实体已删除，
数据库表由迁移 `RemoveSharingAndMessage` 删除。`x_sharings` / `x_messages` 不再属于模型。

**Signed archive routes** (Go `/ad/`, `/ap/`, `/ae/`):
- ~~`/ad/*path` — archive signed download (GET + HEAD)~~ **Implemented** (`SignEndpoints`, P1-5) — reuses `ISignService` + delegates `ArchiveListAsync`/`ArchiveDecompressAsync`; 501 when the driver has no archive support.
- ~~`/ap/*path` — archive signed proxy (GET + HEAD)~~ **Implemented** (same).
- ~~`/ae/*path` — archive signed internal extract (GET + HEAD)~~ **Implemented** (same).

~~**Sign endpoint HEAD methods**: Go registers `HEAD /d/*path` and `HEAD /p/*path`; .NET only has `GET`.~~ **Implemented** — `SignEndpoints` now registers `HEAD /d/{**path}` and `HEAD /p/{**path}` via `MapMethods`, used by media players/download managers to probe size/Range support.

**Auth/Me routes**:
- ~~`/api/auth/login/ldap` — LDAP login~~ **Implemented** (`JwtService.LoginLdapAsync`；未配置 LDAP 时返回 501)
- ~~`/api/me/sshkey/{list,add,delete}` — SSH public-key management~~ **Implemented** (`MeEndpoints` + `SshKeyService`): `GET /me/sshkey/list` returns paged `{content, total}`; `POST /me/sshkey/add` body `{title, key}` computes `SHA256:base64` fingerprint; `POST /me/sshkey/delete?id=` returns remaining keys. `SshKey` model gained `LastUsedTime` (migration via `ALTER TABLE x_sshkeys ADD COLUMN`).
- ~~`/api/authn/{delete_authn,getcredentials}` — WebAuthn credential delete/list~~ **Implemented** (`AuthEndpoints` AuthnEndpoints): `POST /delete_authn`, `GET /getcredentials` via `IWebAuthnService` (403 when WebAuthn disabled).

**Fs routes**:
- ~~`/api/fs/regex_rename` — regex batch rename~~ **Implemented** (`POST /fs/regex_rename`, body `{src_dir, src_name_regex, new_name_regex}` → `FileSystemService.RegexRenameAsync`). The frontend computes names client-side and uses `/batch_rename`, so this is Go-API completeness.
- ~~`/api/fs/recursive_move` — recursive move~~ **Implemented** (`FsEndpoints.RecursiveMoveAsync`; Go alias for single-src move)
- ~~`/api/fs/form` — form upload~~ **Implemented** (`PUT /api/fs/form`, multipart; path from `File-Path` header. `/put` still handles stream uploads)
- ~~`/api/fs/get_direct_upload_info` — direct (client-side) upload info~~ **Implemented** (`POST /api/fs/get_direct_upload_info`)
- ~~`/api/fs/batch_rename`~~ **Implemented** (`POST /fs/batch_rename` body `{src_dir, rename_objects:[{src_name,new_name}]}`; prepends `src_dir` to form full paths, then calls `BatchRenameAsync`. The older `/rename_batch` endpoint with `{items:[{src_name,new_name}]}` full paths is retained for API compat.)
- ~~`/api/fs/other` — misc fs operations~~ **Implemented** (`MapMethods("/other", ["GET", "POST"])` → `IFileSystemService.OtherAsync`，驱动特有操作如 AliyundriveOpen 的 `video_preview`)

**Admin routes**:
- ~~`/api/admin/user/sshkey/{list,delete}` — admin SSH-key management~~ **Implemented** (`AdminEndpoints`): `GET /admin/user/sshkey/list?uid=` and `POST /admin/user/sshkey/delete?uid=&id=`; reuses `SshKeyService` with `isAdmin: true` so admins can manage any user's keys.
- ~~`/api/admin/setting/delete`, `/setting/default`, `/setting/reset_token`~~ **Implemented** (`AdminEndpoints`): `delete` removes a key; `default?group=` restores `DbInitializer.DefaultSettings` for the group; `reset_token` rotates the JWT secret (updates singleton `AppConfiguration` + persists to `jwt_secret` file + updates bearer `TokenValidationParameters` via `IOptionsMonitor` so existing tokens are invalidated immediately).
- ~~`/api/admin/setting/set_{aria2,qbit,transmission,115,115_open,123_pan,123_open,pikpak,thunder,thunderx,thunder_browser}` — 11 offline-download-tool config routes~~ **Implemented** — 12 routes incl. `set_guangyapan` (`guangyapan_temp_dir`).
- ~~`/api/admin/index/{build,update,stop,clear,progress}` — search-index management (5 routes)~~ **Implemented** — `SearchService` (singleton) walks the filesystem via `IFileSystemService.ListAsync` in a fire-and-forget `Task.Run`, tracking progress in-memory. Routes: `POST /admin/index/{build,update,stop,clear}` (body `{paths, max_depth}` for build/update), `GET /admin/index/progress` returns `{obj_count, is_done, last_done_time, error}` matching the frontend `Progress` type. `ISearchService`/`IndexProgress` updated: `BuildIndexAsync`/`UpdateIndexAsync` now take `(IReadOnlyList<string> paths, int maxDepth)`; `IndexProgress` gained `LastDoneTime` + `Error`. Index entries ARE persisted when `search_index=database` (table `x_search_index`); `bleve` backend not implemented — `search_index=bleve` falls back to live filesystem `SearchAsync`. **Incremental indexing IS now implemented** (Phase 13): `auto_update_index` setting gates it; `FileSystemService` publishes list/delete events to `IObjsUpdateHooks` (singleton publish/subscribe registry), `SearchService` subscribes in its constructor and does localized `UpdateAsync`/remove-trees. Startup calls `ISearchService.InitIndexAsync()` (mirrors Go `bootstrap.InitIndex`) — restores persisted `last_done_time`, resets a crash-left `running` state to `idle`; no full auto-rebuild on storage load (same as Go). **Search access-control filtering** mirrors Go `search.go` SearchFiltered: `SearchAsync(req, user)` filters results by the user's `BasePath` (`IsSubPath`) and nearest `Meta` (hide regex / read_users / password, with `CanSeeHides`/`CanAccessWithoutPassword` permission bits on `User`). **Incremental updates are serialized per-parent** (mirrors Go `internal/search/update_lock.go`): a static `Dictionary<parent, UpdateLock>` of semaphore+refcount entries queues same-directory diffs while allowing different parents to run in parallel.
- ~~`/api/admin/scan/{stop,progress}` — only `/scan/{path}` (start) exists~~ **Implemented** — `POST /admin/scan/start` (body `{path, limit}`), `POST /admin/scan/stop`, `GET /admin/scan/progress` (returns `{obj_count, is_done}` matching frontend).

**Task routes**:
- ~~`/api/task/cancel_some`, `/delete_some`, `/retry_some` — batch operations~~ **Implemented** — TaskEndpoints refactored to frontend's `/api/task/{type}/...` path pattern. Batch ops take `string[]` body, return `{data: {tid: errorMsg}}` (empty = all succeeded). Added `ClearSucceededAsync`, `RetryFailedAsync`, `CancelSomeAsync`, `DeleteSomeAsync`, `RetrySomeAsync` to `ITaskService`/`TaskService`.
- ~~`/api/task/clear_succeeded`, `/retry_failed`~~ **Implemented** (see above).

**Misc public routes**:
- ~~`/i/:link_name` — Plist (iOS video streaming)~~ **Implemented** (`MiscEndpoints.MapMiscApi`; decodes base64 `[url]/[name@identifier]`, emits Apple plist XML for IPA install)
- ~~`/favicon.ico`, `/robots.txt`, `/manifest.json`~~ **Implemented** (`MiscEndpoints`): `/manifest.json` returns PWA manifest using `site_title` from settings; `/robots.txt` returns `User-agent: *\nAllow: /`; `/favicon.ico` 302-redirects to the `logo` setting (404 if unset).

**初始化向导**（Go v4.2.6 `feat!(init)` #3041，`server/handles/setup.go`）：
- ~~`GET|POST /api/public/init_status` — 系统是否已初始化（是否已存在管理员）~~ **Implemented** (`PublicEndpoints`) → `Resp<{initialized: bool}>`；判定复用了新增的 `IUserService.GetAdminAsync`（无管理员时 404，镜像 Go `op.GetAdmin` / `gorm.ErrRecordNotFound`）。
- ~~`POST /api/public/init/setup` — 创建首个管理员 + 设置站点名~~ **Implemented**：body `{username, password, site_title}`；先校验必填，再拒绝"已初始化"（400 `system has already been initialized`），密码 `< 4` 返回 400，随后建号（单用户产品下不再设 Role/BasePath/Permission）并写入 `site_title` 设置项。前端安装向导据此实现。

### Driver extension interfaces (defined in `IFileSystemDriverExtensions.cs`)

- ~~`IFileSystemArchiveReader` — `ListArchiveEntriesAsync`~~ **Implemented on `LocalDriver`** via `OpenList.Drivers.Archive.SharpCompressArchiveSupport` (zip/rar/7z/tar/gz, SharpCompress). Any VFS-backed driver can reuse the helper.
- ~~`IFileSystemArchiveDecompress` — `DecompressAsync`~~ **Implemented on `LocalDriver`** (same helper; ZipSlip-guarded).
- `IFileSystemDirectUploader` — `GetDirectUploadInfoAsync`; no implementation
- `IFileSystemWithDetails` — no implementation

Implemented extensions: `IFileSystemLinkProvider` (WebDAV, S3, AliyundriveOpen), `IFileSystemUploader` (WebDAV, S3, FTP, SFTP, AliyundriveOpen).

**Download channel** (`IFileSystemLinkProvider.GetFileLinkAsync(path, proxy, ct)`): the second entry point next to `GetLinkAsync`, driving `/d/` (302 to the direct URL when `proxy:false`) and `/p/` (server-side proxy stream when `proxy:true` → `FileLink.RangeReader`, a `ProxyRangeReader` opening `[start, start+length)`). The **default interface implementation returns null deliberately**: S3/WebDAV `GetLinkAsync` hands back *unsigned* URLs, so a 302 would turn working downloads into 403s. Only drivers that implement `GetFileLinkAsync` explicitly (cloud drivers) join the channel; everything else falls back to the generic VFS streaming path. `FileDownloadHelper.StreamViaProxyAsync` maps `CallbackCapacityException` to 503 + `Retry-After`, and `HEAD` returns headers without ever calling the reader (a HEAD must not burn Aliyun callback quota).

## API 对齐进展（2026-08-16，对照 Go main / 前端 v4.2.5）

对照 Go main / 前端 v4.2.5（2026-08-16）落地的 P0+P1+P2 项（不含 Cloud 驱动）：

- **Multipart 分片上传**（新增，前端破坏性缺口）：`/api/fs/multipart/{init,chunk,status,complete,abort}`。`IMultipartUploadService`/`MultipartUploadService`（会话内存 + 临时文件缓冲，窗口 8 分片流控 429、断点续传、failed_retriable）；`MultipartEndpoints`。POST 读 body，chunk 走 PUT。**设置门控**：`multipart_enabled`（默认 true）关闭时 `/init` 返回 403；`multipart_chunk_size`（MB，默认 10）作为客户端分片大小上界（`ResolveChunkSize`，1 MB 下限）；chunk 端点无论结果都**有界排空请求体**（镜像 Go MultipartChunk 的 io.LimitReader+io.Copy(io.Discard)），避免拒绝的分片污染客户端连接池。**会话 GC**（镜像 Go `internal/multipart` StartGC）：滑动 TTL 30 分钟不活动回收会话并清理临时目录，`Program.cs` 启动时清扫上次运行遗留的孤儿临时目录并启动周期回收。
- **归档驱动**：`OpenList.Drivers/Archive/SharpCompressArchiveSupport` + `LocalDriver` 实现 `IFileSystemArchiveReader/Decompress`（zip/rar/7z/tar/gz，ZipSlip 防护）→ `/fs/archive/*`、`/ad /ap /ae`、`/sad` 全部可用。
- **MCP 端点**：`/mcp`（Streamable HTTP + JSON-RPC 2.0，admin-only，`MCP.Enable` 开关，未启用 403）。`IMcpServerService`/`McpServerService`（会话 TTL 30min、128 全局/16 用户）+ `McpEndpoints`。工具：`openlist.fs.list/get/link`。
- **路由方法兼容（Go Any）**：`/fs/{list,get,dirs,search,other,archive/meta,archive/list}`、`/public/{settings,archive_extensions,offline_download_tools}`、`/ping` 均接受 GET+POST（POST 读 body / GET 绑 query，`RequestBinder`）。
- **`/api/fs/regex_rename`**：`POST`，body `{src_dir, src_name_regex, new_name_regex}` → `FileSystemService.RegexRenameAsync`。
- **`/api/fs/link` 收紧为 admin-only**（对齐 Go `AuthAdmin`）。
- **S3 网关鉴权加固（P2）**：`S3Endpoints.ResolveUserAsync` 原在 JWT 中间件未捕获时把任何 token 原样接受为硬编码 Admin guest（安全洞）。现经 `IAuthService.ValidateTokenAsync` 校验 token → `IUserService.GetAsync` 加载真实用户，无效 token / 禁用用户一律返回 401。支持 SigV4 `Credential=<jwt>` / `AWS` / `Bearer` / 裸 token 四种头形态。
- **`/api/admin/task/*` 别名**：`TaskEndpoints.MapTaskRoutes` 供 `/api/task` 与 `/api/admin/task` 复用（旧自动化脚本兼容）。
- **`/debug/*`**：`DebugEndpoints`（`gc`/`hide_privacy`/`path/{**path}`），仅 Development 注册。
- **`set_guangyapan`**：`POST /admin/setting/set_guangyapan`（存 `guangyapan_temp_dir`）。

**前端关联**：`frontend/` 自 M5（2026-10-26）起是本仓库自有的 Vue 3 SPA，`pnpm build` 把产物直接写在 `frontend/` 根（`index.html` + `assets/` + `public/` 的副本，没有 `dist/` 层），
后端 `DistDir=../../frontend` 天然匹配。此前的上游 SolidJS 子模块（`OpenListTeam/Openlist-Frontend`，v4.2.5 / commit `feae2d0`）曾在 `frontend-legacy/` 留作移植参考；**2026-10-29 已连同 `.gitmodules` 一起删除**（移植清单已清空，不再需要对照）。`src/Example.Tests` 残留工程已删除。

## 安全修复对齐（2026-10-17，对照 Go v4.2.7）

上游 `ea10624f` 的安全修复只在 .NET 侧命中 3 处真实缺口（其余改动涉及未移植驱动，见下）：

- **1. 批量 move/copy/remove 的 `names` 未做纯名称校验（目录穿越）**：`.NET` 的 `UPath.Normalize` 会把 `\` 归一化为 `/` **并解析 `..`**，而 `MoveBatchAsync` / `CopyBatchAsync` 以及 `/api/fs/remove` 都是直接用 `UPath.Combine(srcDir, name)` / `JoinPaths(dir, names)` 拼接后下传，于是 `names: ["..\\..\\secret.txt"]` 可越出 `src_dir`/`dir` 读写任意路径。修复镜像 Go `server/handles/fsmanage.go` 的 `checkRelativePath`：新增 `UPath.IsValidName(name)`（非空、非 `.`、非 `..`、不含 `/` 与 `\`），`FileSystemService` 两处批量循环与 `FsEndpoints` 的 `/remove` 均在拼接前校验，命中即返回 403 `using relative path is not allowed`（Go `errs.RelativePath`）。
  - 当时的「残留缺口」注释（BasePath 未强制）已随 BasePath 整体移除而失效 —— 见下节。
- **2. 搜索结果目录节点用父目录解析 Meta（本目录自身的隐藏/密码 Meta 被漏判）**：`SearchService.CanAccessNode` 原先无论文件还是目录都用 `node.Parent` 查最近 Meta，导致挂在目录节点自身的 `hide`/`password`/`read_users` 设置不生效。修复镜像 Go `isSearchNodeAccessible`：目录节点以**自身路径** `node.Parent/node.Name` 解析 Meta，文件节点仍用 `node.Parent`。（`read_users` 白名单已随多用户语义移除，见下节。）
- **3. SSO 回调 postMessage 用 `"*"` 作为 targetOrigin（令牌可被任意页面窃取）**：`RenderSsoCallbackHtml` 原先硬编码 `window.opener.postMessage(payload, "*")`，任何页面只要开弹窗并指向 SSO 回调地址即可收走 `token`。修复镜像 Go `ssologin.go` 的 `ssoTargetOrigin`：新增 `sso_postmessage_origin` 设置项（Group 7，Public，默认 `""`），按「配置的合法源 → API 自身源 → `"/"`」三级回退；配置值须为纯 scheme+host 的 http/https 源，含 `UserInfo`/路径/查询串/片段或非 http(s) 协议一律视为非法并回退（`AuthEndpoints.SsoTargetOrigin`）。`/sso_callback`、`/get_sso_id`、`/sso_get_token` 三个入口都改用解析结果。

**无需合并的上游改动**：`139`/`189pc`/`lanzou`/`onedrive` 驱动修复对应未移植驱动；S3 直传（`IFileSystemDirectUploader` 未实现）；gzip 手工解压 bug（.NET 用 `HttpClient.AutomaticDecompression`）；代理请求头上游黑名单（.NET 无客户端请求头透传管道）；S3 `CommonPrefixes` 尾斜杠（.NET 已自带）。

## BasePath / 权限位已整体移除（2026-11-16）

早期按 Go 语义铺开的「用户 BasePath 目录隔离 + 权限位门禁」在单用户产品下已无意义，随之删除：

- `User.BasePath` / `User.Permission` / `User.Role` / `User.IsBuiltIn` 四个列与 `UserRole` 枚举消失
  （迁移 `RemoveMultiUserColumns`，sqlite + postgres 各一份）。
- `UPath.TryJoinBasePath` / `User.TryJoinPath` / `FsEndpoints.JoinGuard` 全部删除；路径只做
  `UPath.FixAndCleanPath` 规整。**`UPath.IsValidName` 的纯名称校验必须保留** —— 它防的是目录穿越
  （`names: ["..\\..\\secret.txt"]`），与 BasePath 无关。
- 权限位 helper（`CanWriteContent`/`CanRename`/`CanMove`/`CanCopy`/`CanRemove`/`CanAddOfflineDownload`/
  `CanManageMediaLibrary`）与 meta 白名单（`ReadUsers`/`WriteUsers`/`*_sub`/`Write`/`WSub`）全部删除。
  写操作只由「路由已认证」保证；meta 只剩隐藏、目录密码、readme、header 四类。
- `FsEndpoints` 的 `PermissionGuard` / `WriteGateAsync` / `MetaWriteGateAsync` / `MetaReadGateAsync` /
  `ContentWriteGateAsync` 删除；WebDAV / S3 / FTP / SFTP / 分片上传的同类门禁同步删除，只剩
  `AuthorizationMetaAsync`（读）与「已登录」判定。
- JWT 不再携带 `base_path` / `permission` claim，`OpenListClaims` 删除；`"admin"` 授权策略改为
  **`RequireAuthenticatedUser()`**（保留策略名，避免改 40+ 处 `RequireAdmin`）。`UserTokenCutoffRegistry`
  保留，唯一用途变成「账号被禁用后即时失效既有 token」。
- 文件访问判定的主线收敛在 `FileAccessService`（scoped）：`FileOperation.Read` 走
  `MetaAccess.CanAccess`（隐藏 + 密码），`ContentWrite` / `MetaWrite` 只要求 `user.IsAdmin()`。
- **登出吊销 / 禁用与删除的 token 失效（2026-11-12 修复）**：`JwtService._revoked` 原先是实例字段，而 `JwtService` 注册为 Scoped —— 登出请求一结束集合就随作用域丢弃，HTTP 侧登出**从未真正生效**。现改为进程级 singleton [`RevokedTokenRegistry`](src/OpenList.Infrastructure/Services/RevokedTokenRegistry.cs)：条目带 token 自身过期时刻并顺带清理过期项，`Program.cs` 的 `OnTokenValidated` 用 `OnMessageReceived` 存进 `HttpContext.Items` 的原始 token 查表；签发 token 时加 `jti`，否则同一秒内重复签发会得到完全相同的字符串（登出后立刻重登会拿回已吊销的那串）。`UserService.UpdateAsync` 的失效条件补上 `Disabled` 变化，`DeleteAsync` 也登记失效 —— 否则被禁用/删除的账号能凭旧 token 操作到过期。局限同 `UserTokenCutoffRegistry`：进程内存，重启清空、多实例各自独立。

## S3 网关增强（2026-09-21，对照 Go v4.2.6）

`S3Endpoints` 在基础对象读写之上补齐了 S3 客户端实际依赖的能力：

- **分片上传（Multipart Upload）**（Go `server/s3/multipart.go` #2813）：`POST /s3/{bucket}/{key}?uploads` 初始化；`PUT …?partNumber=N&uploadId=X` 上传分片；`POST …?uploadId=X` 完成（body 为 `CompleteMultipartUpload` XML）；`DELETE …?uploadId=X` 中止；`GET /s3/{bucket}?uploads` 列出进行中上传。新增 `S3MultipartStore`（singleton，`src/OpenList.Server/Services/S3MultipartStore.cs`）：分片流式落盘到 `%TEMP%/openlist-s3-multipart/{uploadId}/part-NNNNN`，支持乱序上传，Complete 时按 partNumber 升序用 `ConcatStream` 合并后走 `PutStreamAsync` 写入目标；校验 parts 升序、逐分片 ETag 匹配、`Content-Length` 不符则报 `IncompleteBody`；失败保留会话以便重试，成功/中止后清理临时目录。**TTL 回收**（镜像 Go `startReaper`）：默认 24h 空闲即回收，间隔 = TTL/4 夹在 [10s, 1h]，可由 `S3.MultipartTTL`（Go duration 字符串，如 `24h`/`30m`）配置；`Program.cs` 启动时清扫上次运行遗留的孤儿目录并启动周期回收。ETag 规则：part = `"md5hex"`，complete = `"hex(md5(concat(part md5 原始字节)))-N"`。
- **ListObjectsV2**：`GET /s3/{bucket}?list-type=2` 返回 `KeyCount` / `ContinuationToken` / `NextContinuationToken` / `StartAfter`，对象先按 key 稳定排序再截断，支持 `continuation-token` / `start-after` 续传（V1 同步补 `marker` / `NextMarker` 与截断）。
- **服务端复制 CopyObject**：`PUT /s3/{bucket}/{key}` 带 `x-amz-copy-source: /srcBucket/srcKey` 头 → 复制到目标并返回 `CopyObjectResult`。
- **批量删除 DeleteObjects**：`POST /s3/{bucket}?delete`（XML `Delete/Object/Key` 列表）→ `DeleteResult`（逐条 `Deleted` 或 `Error`）。
- **Range 请求**：`GET /s3/{bucket}/{key}` 支持 `Range`，返回 **206 + `Content-Range`**（对应 Go `server/s3/range.go`）；`HEAD` 返回 `Accept-Ranges: bytes`。
- **实现注意**：解析请求体 XML 必须**异步**读取（`StreamReader.ReadToEndAsync` → `XmlDocument.LoadXml`）——ASP.NET Core 默认 `AllowSynchronousIO=false`，直接 `XmlDocument.Load(Request.Body)` 会抛 `InvalidOperationException` 并导致 Complete/DeleteObjects 静默失败（返回 400 / 空结果）。

## Known Issues

- ~~**WebDAV 集成测试挂起**~~ **已澄清并解封（2026-11-01）**：`Delete_RemovesFile` 曾被 `[Skip]`，理由是「首个 WebDAV 请求无限挂起」。复核结论是**误判**：真实服务器上 `OPTIONS/PUT/GET/PROPFIND/DELETE` 全部毫秒级正常（DELETE 返回 204、磁盘文件确实消失、事后 GET 404），套件里连跑 3 轮 16/16 全绿。`[Skip]` 已摘掉，并给整个 `WebDavEndpointsTests` 加了 `[Timeout(60_000)]` —— 以后真挂了要快速失败，而不是挂住整轮。`/dav` 的写路径现在由 `webdav` 轮守着（`verify-webdav.mjs`，30 条），不再只有手工探测。
- Cloud 驱动（Phase 9，Go 侧 89 个驱动）：公共地基 + **3 个具体驱动**已落地（`AliyundriveOpen` 完整读写；`Pan115` / `PikPak` 只读），其余待移植：
  - ✅ 地基（已实现并有单测）：`IStorageAdditionSink`（token 回写）、`RequestRateLimiter`（每驱动限流）、`OAuthTokenRefresher`（OAuth 刷新）、`CloudDriverBase`（共享 HTTP + 三者串联）、`CallbackLimiterRegistry` / `CallbackRangeReader`（阿里云回调配额与读端）、`AliyunLimiterRegistry`（按阿里云 user 共享的三档限流：list 3.9/s、link 0.9/s、other 14.9/s，引用计数归零即回收，`""` 为不回收的全局槽位）。
  - ✅ **`AliyundriveOpen`（`src/OpenList.Drivers/Cloud/AliyundriveOpen/`）核心 API 已移植**：`InitAsync` 两阶段初始化（全局限流槽位调 `getDriveInfo` 取 `drive_id`/`user_id` → 换成按用户共享的限流器 + 回调准入）→ 挂载 `AliyundriveOpenFileSystem`（路径 ↔ `file_id` 解析，结果进缓存，避免同一路径反复下钻）。已实现：令牌刷新（在线续期 API / 自建应用 `oauth/access_token` + JWT `sub` 一致性校验）、列目录自动翻页（200/页）、直链与代理下载、新建/移动/改名/复制/删除（`remove_way` 决定回收站或彻底删除）、上传（可选 `pre_hash` 秒传 → 分片 PUT → `complete`，分片阶梯对齐 Go `calPartSize`）。`Alert` 为 info 级提示。
  - ⚠️ 两点与 Go 的已知差异：未移植 `InitReference`（同账号多挂载点共用 access token；限流与回调配额仍按 `user_id` 正确共享），以及 Go 在 Move/Rename/Copy 后清理目标目录同名残留的行为（本实现保持「同名唯一」语义）。**均未在真实账号上验证过。**
  - ✅ **`Pan115`（`src/OpenList.Drivers/Cloud/Pan115/`）与 `PikPak`（`Cloud/PikPak/`）**：定位是「云下载来源」，`NoUpload => true`，只读浏览 / 直链 / 建目录 / 删除 / 移动改名。115 走网页 Cookie（`webapi.115.com`，无官方开放 API），PikPak 走开放 API（用户名密码或 `refresh_token` 续期，内置 Web 客户端常量）。**均未在真实账号上验证过。** 云离线下载工具已于 2026-12-02 落地：驱动实现 `IOfflineDownloadDriver`（提交 / 列表 / 删除），`CloudOfflineTool` 在 `115_temp_dir` / `pikpak_temp_dir` 下建任务子目录并取回产物；115 添加任务使用 m115 加密报文。工具名 `115 Cloud` / `PikPak`，任务类型 `115_down|115_transfer`、`pikpak_down|pikpak_transfer`。
  - 待移植的其余云驱动（按 Go 体量由小到大可选）：`wopan`(294 行)、`mega`(387)、`weiyun`(507)、`teambition`(577)、`dropbox`(607)、`google_drive`(730)、`onedrive`(739)、`quark_open`(894)、`quark_uc`(941)、`aliyundrive_open`(1065)、`123_open`(1156)、`baidu_netdisk`(1266)、`189`(1339)、`lanzou`(1465)、`thunder`(1509)、`guangyapan`(1666)。
  - 移植参考实现顺序建议：以 `AliyundriveOpen` 为模板（`x/` 下的 `AliyunLimiterRegistry` 是三档配额驱动可直接照搬的范式），按上表由小到大逐个补齐。
