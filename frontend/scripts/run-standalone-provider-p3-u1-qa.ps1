param([switch]$Run)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$front=Join-Path $repo 'frontend'
$expected='C:\Users\hiyan\OpenList.Net-provider-admin-p3-20270102'
if($repo -ne $expected){throw "Unexpected source-only candidate: $repo"}
$origin='G:\Code\Dotnet\OpenList.Net-standalone-directory-backup-delete-20270101\frontend'
$sourceModules=Join-Path $origin 'node_modules'
$sourceCommit='f9a1c0baf019860bd126fb05bcb045a35dd85f8c'
$base='ccc83d6c02f14f60db883c191c362745f49edb8e'
git -C $repo merge-base --is-ancestor $sourceCommit HEAD
if($LASTEXITCODE -ne 0){throw 'P3-U1 candidate commit is missing'}
if((git -C $repo rev-parse "$sourceCommit^") -ne $base){throw 'P3-U1 candidate base mismatch'}
if(@(git -C $repo remote -v).Count -ne 0){throw 'Candidate must have no remote'}
$paths=@(git -C $repo status --porcelain)
if($paths.Count -ne 0){throw 'Start from a clean committed candidate'}
$lock=(Get-FileHash -LiteralPath (Join-Path $front 'pnpm-lock.yaml') -Algorithm SHA256).Hash
if($lock -ne '7C4D81AF1CDFD0A396BCA317E6B2296C7B92E35ED5ADFCBBB9763A12AC2C975D' -or
   $lock -ne (Get-FileHash -LiteralPath (Join-Path $origin 'pnpm-lock.yaml') -Algorithm SHA256).Hash){throw 'Lock mismatch'}
$package=Get-Content -LiteralPath (Join-Path $front 'package.json') -Raw | ConvertFrom-Json
$packages=@($package.dependencies.PSObject.Properties.Name)+@($package.devDependencies.PSObject.Properties.Name)
if($packages.Count -ne 47){throw 'Unexpected direct dependency count'}
$moduleTargets=@()
foreach($name in ($packages | Sort-Object)){
    $source=Join-Path $sourceModules ($name.Replace('/','\'))
    $link=Get-Item -LiteralPath $source
    if($link.LinkType -ne 'SymbolicLink' -or @($link.Target).Count -ne 1){throw "Expected installed direct package link: $name"}
    $target=[string]$link.Target
    # DirectoryInfo lacks .Directory. Resolve the relative link against the
    # direct link's actual parent, rather than the current PowerShell cwd.
    $t=[string]$link.Target
    if([IO.Path]::IsPathFullyQualified($t)){$target=[IO.Path]::GetFullPath($t)}
    else{$target=[IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $source) $t))}
    $approvedStore=([IO.Path]::GetFullPath((Join-Path $sourceModules '.pnpm'))).TrimEnd('\')+'\'
    if(-not $target.StartsWith($approvedStore,[StringComparison]::OrdinalIgnoreCase)){throw "Dependency escaped approved existing store: $name"}
    $json=Join-Path $target 'package.json';if(-not(Test-Path -LiteralPath $json -PathType Leaf)){throw "Missing dependency $name"}
    $data=Get-Content -LiteralPath $json -Raw|ConvertFrom-Json
    $moduleTargets+=[pscustomobject]@{name=$name;source=$source;target=$target;version=$data.version;sha256=(Get-FileHash -LiteralPath $json -Algorithm SHA256).Hash}
}
$node=(Get-Command node -CommandType Application | Select-Object -First 1).Source
if((& $node --version) -ne 'v24.13.0'){throw 'Node version mismatch'}
$vitest=Join-Path (($moduleTargets|Where-Object name -eq 'vitest').target) 'vitest.mjs'
$tsc=Join-Path (($moduleTargets|Where-Object name -eq 'typescript').target) 'lib\tsc.js'
if(-not(Test-Path -LiteralPath $vitest -PathType Leaf) -or -not(Test-Path -LiteralPath $tsc -PathType Leaf)){throw 'CLI missing'}
$moduleTargets|Select name,version,target|Format-Table -AutoSize
if(-not $Run){Write-Output 'PLAN ONLY: 47 direct junctions, C-only QA cache and config; no files created or tests started.';return}
function Snapshot-ExistingCache {
    $entries=@()
    foreach($leaf in @('.vite','.vite-temp')){
        $root=Join-Path $sourceModules $leaf
        if(-not(Test-Path -LiteralPath $root)){ $entries+=@{path=$root;exists=$false};continue }
        $item=Get-Item -LiteralPath $root
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Existing cache root is a reparse point'}
        $entries+=@{path=$root;exists=$true;lastWriteUtc=$item.LastWriteTimeUtc.Ticks}
        foreach($f in @(Get-ChildItem -LiteralPath $root -Recurse -Force -File | Sort-Object FullName)){
            $entries+=@{path=$f.FullName;length=$f.Length;lastWriteUtc=$f.LastWriteTimeUtc.Ticks}
        }
    }
    $entries | ConvertTo-Json -Depth 4 -Compress
}
function Snapshot-Modules {
    @($moduleTargets|ForEach-Object{
        $l=Get-Item -LiteralPath $_.source
        $j=Join-Path $_.target 'package.json'
        [ordered]@{name=$_.name;target=[string]$l.Target;manifestSha=(Get-FileHash -LiteralPath $j -Algorithm SHA256).Hash;modified=(Get-Item -LiteralPath $j).LastWriteTimeUtc.Ticks}
    })|ConvertTo-Json -Depth 4 -Compress
}
$beforeCache=Snapshot-ExistingCache
$beforeModules=Snapshot-Modules
$localModules=Join-Path $front 'node_modules'
if(-not(Test-Path -LiteralPath $localModules)){New-Item -ItemType Directory -Path $localModules|Out-Null}
if((Get-Item -LiteralPath $localModules).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Local node_modules must be a real C directory'}
foreach($m in $moduleTargets){
    $dst=Join-Path $localModules ($m.name.Replace('/','\'))
    $parent=Split-Path -Parent $dst
    if(-not(Test-Path -LiteralPath $parent)){New-Item -ItemType Directory -Path $parent|Out-Null}
    if((Get-Item -LiteralPath $parent).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Local scope directory must be a real C directory'}
    if(Test-Path -LiteralPath $dst){
        $existing=Get-Item -LiteralPath $dst
        if($existing.LinkType -ne 'Junction' -or [IO.Path]::GetFullPath([string]$existing.Target) -ne $m.target){throw "Unexpected existing local dependency $($m.name)"}
    }else{New-Item -ItemType Junction -Path $dst -Target $m.target|Out-Null}
}
# Refuse shared caches or a linked virtual store. The local junctions only point
# at package code; all generated test output and config loaders remain in C.
foreach($leaf in @('.pnpm','.vite','.vite-temp')){
    $path=Join-Path $localModules $leaf
    if((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected shared virtual store/cache'}
}
$runId=[Guid]::NewGuid().ToString('N')
$qa=Join-Path 'C:\Users\hiyan' "OpenListQA-P3U1-$runId"
New-Item -ItemType Directory -Path $qa|Out-Null
$cache=Join-Path $qa 'vite-cache'
$cacheJson=ConvertTo-Json $cache -Compress
$config=Join-Path $front ".p3-u1-$runId.config.ts"
$configSrc=@"
import base from "./vitest.config.ts";
export default { ...base, cacheDir: $cacheJson };
"@
Set-Content -LiteralPath $config -Value $configSrc -Encoding utf8
$sha=(Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
Copy-Item -LiteralPath $config -Destination (Join-Path $qa 'vitest-config.ts')
$beforeCache|Set-Content -LiteralPath (Join-Path $qa 'source-cache-before.json') -Encoding utf8
$beforeModules|Set-Content -LiteralPath (Join-Path $qa 'source-modules-before.json') -Encoding utf8
$moduleTargets|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $qa 'dependency-targets.json') -Encoding utf8
function Invoke-OwnedNode([string[]]$Arguments,[string]$Name){
    $stdout=Join-Path $qa "$Name.stdout.txt";$stderr=Join-Path $qa "$Name.stderr.txt"
    $proc=Start-Process -FilePath $node -ArgumentList (($Arguments|ForEach-Object{'"'+$_.Replace('"','\"')+'"'}) -join ' ') -WindowStyle Hidden -WorkingDirectory $front -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    "RUN $Name PID=$($proc.Id)" | Tee-Object -FilePath (Join-Path $qa 'run.log') -Append
    $proc.WaitForExit()
    $proc.Refresh()
    "EXIT $Name=$($proc.ExitCode)" | Tee-Object -FilePath (Join-Path $qa 'run.log') -Append
    $children=@(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($proc.Id)")
    if($children.Count -ne 0){throw "Owned runner descendants still active: $($children.ProcessId -join ',')"}
    if($proc.ExitCode -ne 0){throw "Owned $Name failed; retain evidence and stop"}
}
try {
    Invoke-OwnedNode @($vitest,'run','--config',$config,'--maxWorkers=1','--minWorkers=1','--no-file-parallelism','--reporter=verbose','--cache=false','src/api/media/standaloneProviderText.spec.ts','src/pages/manage/media/StandaloneProviderEditor.spec.ts') 'vitest'
    Invoke-OwnedNode @($tsc,'--noEmit','-p',(Join-Path $front 'tsconfig.json')) 'typecheck'
}finally{
    $afterCache=Snapshot-ExistingCache;$afterModules=Snapshot-Modules
    $afterCache|Set-Content -LiteralPath (Join-Path $qa 'source-cache-after.json') -Encoding utf8
    $afterModules|Set-Content -LiteralPath (Join-Path $qa 'source-modules-after.json') -Encoding utf8
    $cacheMatch=$beforeCache -ceq $afterCache;$moduleMatch=$beforeModules -ceq $afterModules
    "SOURCE_CACHE_MATCH=$cacheMatch SOURCE_MODULES_MATCH=$moduleMatch QA=$qa" | Tee-Object -FilePath (Join-Path $qa 'run.log') -Append
    if((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ne $sha){throw 'Owned generated config changed'}
    # Remove only the exact config created above; copy remains in QA evidence.
    Remove-Item -LiteralPath $config
    if(-not $cacheMatch -or -not $moduleMatch){throw 'Existing dependency or cache changed: stop, preserve evidence'}
}
git -C $repo status --short
