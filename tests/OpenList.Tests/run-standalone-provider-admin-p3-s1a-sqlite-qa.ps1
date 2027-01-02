param([switch]$Run)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
if($repo -ne 'C:\Users\hiyan\OpenList.Net-provider-admin-p3-20270102'){throw 'Unexpected repo'}
$commit='e0ba1fd4b23012ec0b7dd691dbc756f487fb1783'
git -C $repo merge-base --is-ancestor $commit HEAD
if($LASTEXITCODE -ne 0 -or @(git -C $repo status --porcelain).Count -ne 0 -or @(git -C $repo remote -v).Count -ne 0){throw 'Use clean exact isolated candidate without remote'}
$expected=[ordered]@{
 'src/OpenList.Media/Endpoints/Management/StandaloneProviderAdminInteractionContracts.cs'='00E02F869BA026FDC42AD7C3B1914DD2A1200929A4E24A3BA0B9AE161424700E'
 'src/OpenList.Media/Endpoints/Management/StandaloneProviderAdminInteractionRoutes.cs'='F9645A16115552948B5250D7F63A440A164FA16284FB226A3E2BDA04FF565FA5'
 'src/OpenList.Media/Endpoints/Management/StandaloneProviderAdminInteractionStore.cs'='E3D946B781E72CFE5C73AB3DA5A33B12E9C3E6C98999B192D296F305DDDFE649'
 'tests/OpenList.Tests/StandaloneProviderAdminInteractionRouteTests.cs'='FDF2CB27BAFA3AA47178F8CFE29292051C8783A0923C198D5306EB615D15CF05'
}
foreach($p in $expected.Keys){if((Get-FileHash -LiteralPath (Join-Path $repo $p)).Hash -ne $expected[$p]){throw "Candidate changed: $p"}}
$methods=@('Default_gate_and_unmapped_confirmation_are_closed','Actual_scoped_search_compare_history_are_readonly_and_opaque',
 'Strict_wire_and_foreign_session_cannot_consume_an_owner_handle','Expired_host_and_restore_generation_invalidate_without_detail',
 'Source_unconfigured_empty_invalid_and_post_dispatch_change_are_bounded','Pending_provider_event_and_cross_library_are_closed_without_dispatch')
$asset='G:\Code\Dotnet\OpenList.Net-standalone-directory-backup-delete-20270101\tests\OpenList.Tests\obj\project.assets.json'
$cache='E:\dotnet\NugetPackage'
$a=Get-Content -LiteralPath $asset -Raw|ConvertFrom-Json
$libs=@($a.libraries.PSObject.Properties|Where-Object {$_.Value.type -eq 'package'}|Sort-Object Name)
$inventory=($libs|ForEach-Object {$_.Name+'='+$_.Value.path}) -join [char]10
$invSha=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($inventory)))
if($libs.Count -ne 137 -or $invSha -ne '6A3C223FE7BD212DCB4A4B734300991F64545075DCCFE8CBBBE915C4969B514A' -or
    @($a.packageFolders.PSObject.Properties.Name).Count -ne 1 -or $a.packageFolders.PSObject.Properties.Name -ne $cache){throw 'Known dependency inventory changed'}
$checks=@()
foreach($lib in $libs){
    $dir=[IO.Path]::GetFullPath((Join-Path $cache $lib.Value.path))
    if(-not $dir.StartsWith($cache+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Package escaped cache'}
    $name=$lib.Name.ToLowerInvariant().Replace('/','.')
    $n=Join-Path $dir ($name+'.nupkg');$m=Join-Path $dir '.nupkg.metadata'
    if(-not(Test-Path -LiteralPath $n -PathType Leaf) -or -not(Test-Path -LiteralPath $m -PathType Leaf)){throw "Cache miss: $($lib.Name)"}
    $checks+=[pscustomobject]@{Name=$lib.Name;Nupkg=$n;Metadata=$m}
}
$dotnet=(Get-Command dotnet -CommandType Application|Select-Object -First 1).Source
if((& $dotnet --version) -ne '10.0.405'){throw 'SDK mismatch'}
$methods|ForEach-Object {"FILTER /*/*/StandaloneProviderAdminInteractionRouteTests/$_"}
"PACKAGE_INVENTORY=$invSha COUNT=$($checks.Count) SOURCE_COMMIT=$commit"
if(-not $Run){'PLAN ONLY: no restore/build/test or files created';return}
function Snapshot-Cache {
    @($checks|ForEach-Object{
        $n=Get-Item -LiteralPath $_.Nupkg;$m=Get-Item -LiteralPath $_.Metadata
        [ordered]@{name=$_.Name;nupkgBytes=$n.Length;nupkgMtime=$n.LastWriteTimeUtc.Ticks;metadataBytes=$m.Length;
            metadataMtime=$m.LastWriteTimeUtc.Ticks;metadataSha=(Get-FileHash -LiteralPath $m.FullName).Hash}
    })|ConvertTo-Json -Compress -Depth 4
}
$before=Snapshot-Cache
$qa=Join-Path 'C:\Users\hiyan' ("OpenListQA-P3S1a-"+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $qa|Out-Null
$before|Set-Content -LiteralPath (Join-Path $qa 'package-cache-before.json') -Encoding utf8
$expected|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $qa 'source-hashes.json') -Encoding utf8
$config=Join-Path $qa 'NuGet.Config'
$xml='<configuration><packageSources><clear/><add key="existingLocalCache" value="E:\dotnet\NugetPackage"/></packageSources><auditSources><clear/></auditSources><config><add key="globalPackagesFolder" value="E:\dotnet\NugetPackage"/><add key="updatePackageLastAccessTime" value="false"/></config></configuration>'
$xml|Set-Content -LiteralPath $config -Encoding utf8
# This script has its own process. Remove names, never inspect or report old
# credentials. TestWebAppFactory assigns a fresh own temporary SQLite path.
$keys=@('OPENLIST_STANDALONE_API_QA_POSTGRES','OPENLIST_TEST_EMPTY_POSTGRES','OPENLIST_STANDALONE_FOUNDATION_POSTGRES','OPENLIST_STANDALONE_REHEARSAL_POSTGRES',
 'OPENLIST_STANDALONE_REHEARSAL_EVIDENCE_DIR','OPENLIST_STANDALONE_FOUNDATION_EVIDENCE_DIR','OPENLIST_STANDALONE_UI_EDGE_SCRIPT','OPENLIST_PRIMARY_METADATA_EDGE_SCRIPT',
 'OPENLIST_STANDALONE_FULL_EDGE_SCRIPT','OpenList__Database__Type','OpenList__Database__DBFile','OpenList__Database__Host','OpenList__Database__Port',
 'OpenList__Database__Name','OpenList__Database__User','OpenList__Database__Password','OpenList__Database__ConnectionString','OpenList__Plugins__DataDirectory',
 'OpenList__Plugins__PreinstalledDirectory','OpenList__Plugins__SkipExternal','OpenList__Proxy','OpenList__JwtSecret','OpenList__AdminUsername','OpenList__AdminPassword',
 'OpenList__Database__TablePrefix','OpenList__TempDir','OpenList__DistDir','PGHOST','PGHOSTADDR','PGPORT','PGDATABASE','PGUSER','PGPASSWORD','PGPASSFILE',
 'PGSERVICE','PGSERVICEFILE','PGOPTIONS','PGSSLMODE','PGAPPNAME','PGCHANNELBINDING','PGDATA','PGSSLCERT','PGSSLKEY','PGSSLROOTCERT','PGSSLCRL','PGSSLCRLDIR',
 'PGSSLCERTMODE','PGSSLMINPROTOCOLVERSION','PGSSLMAXPROTOCOLVERSION','PGKRBSRVNAME','PGGSSLIB','PGGSSENCMODE','PGTARGETSESSIONATTRS',
 'PGCONNECT_TIMEOUT','PGREQUIREAUTH','PGLOADBALANCEHOSTS','PGCLIENTENCODING','PGSYSCONFDIR','ASPNETCORE_URLS','DOTNET_URLS',
 'ASPNETCORE_HTTP_PORTS','ASPNETCORE_HTTPS_PORTS','URLS','HTTP_PORTS','HTTPS_PORTS')
foreach($k in $keys){$envPath='Env:'+$k;Remove-Item -LiteralPath $envPath -ErrorAction SilentlyContinue;if(Test-Path -LiteralPath $envPath){throw "Process environment key still present: $k"}}
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false';$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER='0';$env:MSBUILDDISABLENODEREUSE='1'
$env:DOTNET_CLI_HOME=Join-Path $qa 'dotnet-home';$env:NUGET_HTTP_CACHE_PATH=Join-Path $qa 'nuget-http'
$env:NUGET_PACKAGES=$cache
$env:OpenList__Database__Type='sqlite';$env:OpenList__Database__TablePrefix='x_';$env:OpenList__Plugins__SkipExternal='true'
$env:OpenList__Log__Enable='false';$env:OpenList__FTP__Enable='false';$env:OpenList__SFTP__Enable='false'
$env:OpenList__AdminUsername='admin';$env:OpenList__AdminPassword='admin';$env:OpenList__DistDir=Join-Path $repo 'frontend'

function Invoke-Owned([string]$Label,[string[]]$Arguments,[int]$Seconds){
    $out=Join-Path $qa "$Label.stdout.txt";$err=Join-Path $qa "$Label.stderr.txt"
    $arg=($Arguments|ForEach-Object{'"'+$_.Replace('"','\"')+'"'}) -join ' '
    $proc=Start-Process -FilePath $dotnet -ArgumentList $arg -WorkingDirectory $repo -PassThru -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError $err
    "RUN $Label PID=$($proc.Id)"|Add-Content -LiteralPath (Join-Path $qa 'run.log') -Encoding utf8
    if(-not $proc.WaitForExit($Seconds*1000)){throw "Timeout PID=$($proc.Id); do not launch another runner"}
    $proc.Refresh()
    "EXIT $Label=$($proc.ExitCode)"|Add-Content -LiteralPath (Join-Path $qa 'run.log') -Encoding utf8
    $children=@(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($proc.Id)")
    if($children.Count){throw "Owned children remain: $($children.ProcessId -join ',')"}
    if($proc.ExitCode -ne 0){throw "First failure $Label; preserve all logs"}
    return $out
}
try{
    $project=Join-Path $repo 'tests\OpenList.Tests\OpenList.Tests.csproj'
    $tmp=Join-Path $qa 'restore-build-temp';New-Item -ItemType Directory -Path $tmp|Out-Null;$env:TEMP=$tmp;$env:TMP=$tmp
    $null=Invoke-Owned 'restore' @('restore',$project,'--configfile',$config,'--source',$cache,'--packages',$cache,'--disable-parallel','-m:1',
        '-p:NuGetAudit=false','-p:RestoreIgnoreFailedSources=false') 180
    $restored=Get-Content -LiteralPath (Join-Path $repo 'tests\OpenList.Tests\obj\project.assets.json') -Raw|ConvertFrom-Json
    $actual=($restored.libraries.PSObject.Properties|Where-Object {$_.Value.type -eq 'package'}|Sort-Object Name|ForEach-Object {$_.Name+'='+$_.Value.path}) -join [char]10
    if($actual -cne $inventory -or @($restored.packageFolders.PSObject.Properties.Name).Count -ne 1 -or $restored.packageFolders.PSObject.Properties.Name -ne $cache -or
        @($restored.project.restore.sources.PSObject.Properties.Name).Count -ne 1 -or $restored.project.restore.sources.PSObject.Properties.Name -ne $cache){throw 'Offline restore proof mismatch'}
    $null=Invoke-Owned 'build' @('build',$project,'-c','Release','--no-restore','-m:1','-p:UseSharedCompilation=false','-p:BuildInParallel=false',
        '-p:NuGetAudit=false','--disable-build-servers') 300
    $runner=Join-Path $repo 'tests\OpenList.Tests\bin\Release\net10.0\OpenList.Tests.dll'
    $runnerSha=(Get-FileHash -LiteralPath $runner).Hash
    "RUNNER_SHA=$runnerSha"|Tee-Object -FilePath (Join-Path $qa 'run.log') -Append
    $pass=0
    foreach($method in $methods){
        $dir=Join-Path $qa $method;New-Item -ItemType Directory -Path $dir|Out-Null
        $env:TEMP=$dir;$env:TMP=$dir;$env:OpenList__Plugins__DataDirectory=Join-Path $dir 'plugins'
        $env:OpenList__Plugins__PreinstalledDirectory=Join-Path $dir 'preinstalled';$env:OpenList__TempDir=Join-Path $dir 'server-temp'
        $env:OpenList__JwtSecret=[Guid]::NewGuid().ToString('N')
        if((Get-FileHash -LiteralPath $runner).Hash -ne $runnerSha){throw 'Test assembly changed'}
        $filter="/*/*/StandaloneProviderAdminInteractionRouteTests/$method"
        $log=Invoke-Owned $method @($runner,'--treenode-filter',$filter,'--maximum-parallel-tests','1') 180
        $text=Get-Content -LiteralPath $log -Raw
        $numbers=@([regex]::Matches($text,'(?m)^\s*[^:\r\n]+:\s*(\d+)\s*\r?$')|Select-Object -Last 4|ForEach-Object{[int]$_.Groups[1].Value})
        if($numbers.Count -ne 4 -or $numbers[0] -ne 1 -or $numbers[1] -ne 0 -or $numbers[2] -ne 1 -or $numbers[3] -ne 0){throw "Not exactly 1 passed: $method"}
        $pass++
        "PASS $method"|Tee-Object -FilePath (Join-Path $qa 'run.log') -Append
    }
    "PRECISE_S1A_PASS=$pass/6"|Tee-Object -FilePath (Join-Path $qa 'run.log') -Append
}
finally{
    $after=Snapshot-Cache;$after|Set-Content -LiteralPath (Join-Path $qa 'package-cache-after.json') -Encoding utf8
    $match=$before -ceq $after
    "SOURCE_PACKAGE_CACHE_UNCHANGED=$match QA=$qa"|Tee-Object -FilePath (Join-Path $qa 'run.log') -Append
    if(-not $match){throw 'Existing E package cache changed; stop and preserve logs'}
}
git -C $repo status --short
