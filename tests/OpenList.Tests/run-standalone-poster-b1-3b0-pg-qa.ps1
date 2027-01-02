# Plan is read-only and the default. Execute phases only in the coordinator's exclusive window.
[CmdletBinding()]
param([ValidateSet('Plan','Sqlite','Postgres')][string]$Phase='Plan',[string]$SqliteEvidenceRoot='')
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$tree='G:\Code\Dotnet\OpenList.Net-standalone-directory-backup-delete-20270101'
$bin='C:\Users\hiyan\FenbiQA-PG17.12-20270101-a2f8eef\portable\pgsql\bin'
$rel=@(
 ,@('b13b0-routes','StandaloneProviderAuthorityCaptureTests','Poster_registered_read_routes_require_exact_body_gate_and_current_scope',1,'api')
)
if($Phase -eq 'Plan'){foreach($c in $rel){Write-Output (($c -join ' | ')+' | SQLite+real PG')};return}
if((Resolve-Path -LiteralPath .).Path -ne $tree -or (git branch --show-current) -ne 'work/standalone-poster-restore-20270102'){throw 'Unexpected worktree or branch.'}
if(git status --porcelain){throw 'B1.3b0 QA requires a committed clean candidate.'}
if((Get-PSDrive G).Free -lt 3GB){throw 'G volume below safety threshold.'}
$sourceFiles=@(
 'src/OpenList.Media.Domain/Domain/StandaloneProviderTextEvent.cs',
 'src/OpenList.Infrastructure/Data/PrimaryMetadataConfiguration.cs',
 'src/OpenList.Infrastructure/Data/OpenListDbContext.cs',
 'src/OpenList.Infrastructure/Backup/BackupSchema.cs',
 'src/OpenList.Infrastructure/Backup/FullBackupService.cs',
 'src/OpenList.Infrastructure/Backup/StandalonePosterArchiveBudget.cs',
 'src/OpenList.Infrastructure/Backup/StandalonePosterRestoreGuard.cs',
 'tests/OpenList.Tests/StandalonePosterArchiveBudgetTests.cs',
 'src/OpenList.Infrastructure/Backup/PrimaryMetadataRestoreGuard.cs',
 'src/OpenList.Infrastructure/Backup/StandaloneProviderHistoryVerifier.cs',
 'src/OpenList.Infrastructure/Backup/StandaloneProviderHistoryValidation.cs',
 'src/OpenList.Infrastructure/Backup/BackupMaintenance.cs',
 'src/OpenList.Infrastructure/Backup/StandaloneProviderRestoreGuard.cs',
 'src/OpenList.Infrastructure/Services/StandalonePosterPngVerifier.cs',
 'src/OpenList.Infrastructure/Services/StandalonePosterPngValidation.cs',
 'src/OpenList.Media/Endpoints/Management/StandalonePosterPipeline.cs',
 'src/OpenList.Media/Endpoints/Management/StandalonePosterIntentJournal.cs',
 'src/OpenList.Media/Endpoints/Management/StandalonePosterDurablePipeline.cs',
 'src/OpenList.Media/Endpoints/Management/StandalonePosterAtomicApply.cs',
 'src/OpenList.Media/Endpoints/Management/StandalonePosterAdminRead.cs',
 'src/OpenList.Media/Endpoints/Management/StandalonePosterReadApproval.cs',
 'src/OpenList.Media/Endpoints/Management/StandalonePosterReadConfirm.cs',
 'src/OpenList.Media/Endpoints/Management/StandalonePosterReadRoutes.cs',
 'src/OpenList.Media/MediaModule.cs',
 'src/OpenList.Media.Domain/Domain/StandalonePosterEvidence.cs',
 'src/OpenList.Migrations.Sqlite/Migrations/20270102110000_StandalonePosterEvidence.cs',
 'src/OpenList.Migrations.Sqlite/Migrations/20270102110000_StandalonePosterEvidence.Designer.cs',
 'src/OpenList.Migrations.Postgres/Migrations/20270102110001_StandalonePosterEvidence.cs',
 'src/OpenList.Migrations.Postgres/Migrations/20270102110001_StandalonePosterEvidence.Designer.cs',
 'tests/OpenList.Tests/StandalonePosterPngVerifierTests.cs',
 'src/OpenList.Media/Endpoints/Management/StandalonePosterAuthorityCapture.cs',
 'src/OpenList.Media/Endpoints/Management/StandaloneWorkEndpoints.cs',
 'src/OpenList.Media/Endpoints/Management/StandaloneManualMetadataEndpoints.cs',
 'src/OpenList.Media/Endpoints/Management/StandaloneMetadataEndpoints.cs',
 'src/OpenList.Migrations.Sqlite/Migrations/20270102100000_StandaloneProviderTextEvidence.cs',
 'src/OpenList.Migrations.Sqlite/Migrations/20270102100000_StandaloneProviderTextEvidence.Designer.cs',
 'src/OpenList.Migrations.Sqlite/Migrations/OpenListDbContextModelSnapshot.cs',
 'src/OpenList.Migrations.Postgres/Migrations/20270102100001_StandaloneProviderTextEvidence.cs',
 'src/OpenList.Migrations.Postgres/Migrations/20270102100001_StandaloneProviderTextEvidence.Designer.cs',
 'src/OpenList.Migrations.Postgres/Migrations/OpenListDbContextModelSnapshot.cs',
 'src/OpenList.Media/Endpoints/Management/StandaloneProviderAuthorityCapture.cs',
 'src/OpenList.Media/Endpoints/Management/StandaloneProviderIntentJournal.cs',
 'src/OpenList.Media/Endpoints/Management/StandaloneProviderAtomicApply.cs',
 'src/OpenList.Media/Endpoints/Management/StandaloneProviderTextPipeline.cs',
 'src/OpenList.Media/Endpoints/Management/StandaloneProviderCandidateFields.cs',
 'tests/OpenList.Tests/StandaloneProviderAuthorityCaptureTests.cs',
 'tests/OpenList.Tests/StandaloneApiTestDatabase.cs',
 'tests/OpenList.Tests/TestWebAppFactory.cs',
 'tests/OpenList.Tests/run-standalone-poster-b1-3b0-pg-qa.ps1'
)
$assemblyNames=@('OpenList.Media.Domain.dll','OpenList.Infrastructure.dll','OpenList.Server.dll','OpenList.Media.dll','OpenList.Migrations.Sqlite.dll','OpenList.Migrations.Postgres.dll')
if($Phase -eq 'Postgres'){
 # The real PG phase must use the same actual source and assemblies proven by the
 # preceding successful exact SQLite/model proof.
 if($SqliteEvidenceRoot -notmatch '^C:\\Users\\hiyan\\OpenListQA-B13b0-Sqlite-[0-9a-f]{32}$'){throw 'Prior isolated SQLite evidence root required.'}
 if((Resolve-Path -LiteralPath $SqliteEvidenceRoot).Path -ne $SqliteEvidenceRoot -or ((Get-Item -LiteralPath $SqliteEvidenceRoot).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Invalid SQLite evidence location.'}
 $prior=Get-Content -LiteralPath (Join-Path $SqliteEvidenceRoot 'evidence\run-status.txt') -Raw -Encoding UTF8
 $dll=(Resolve-Path -LiteralPath 'tests\OpenList.Tests\bin\Release\net10.0\OpenList.Tests.dll').Path
 if(-not $prior.Contains('exact HEAD '+(git rev-parse HEAD)) -or -not $prior.Contains('exact tree '+(git rev-parse 'HEAD^{tree}'))){throw 'Exact SQLite candidate object proof missing.'}
 if(-not $prior.Contains('B1.3b0 SQLite one exact cases done. No PG started.') -or -not $prior.Contains('test runner SHA256 '+(Get-FileHash -LiteralPath $dll).Hash)){throw 'Exact previously tested runner proof missing.'}
 foreach($source in $sourceFiles){if(-not $prior.Contains('source SHA256 '+(Get-FileHash -LiteralPath $source).Hash+' '+$source)){throw ('Exact SQLite source proof missing: '+$source)}}
 foreach($name in $assemblyNames){$a=Join-Path (Split-Path -Parent $dll) $name;if(-not (Test-Path -LiteralPath $a) -or -not $prior.Contains('assembly SHA256 '+(Get-FileHash -LiteralPath $a).Hash+' '+$name)){throw ('Exact SQLite assembly proof missing: '+$name)}}
}
$root=Join-Path 'C:\Users\hiyan' ('OpenListQA-B13b0-'+$Phase+'-'+[Guid]::NewGuid().ToString('N'))
if(Test-Path -LiteralPath $root){throw 'Existing QA root.'}
New-Item -ItemType Directory -Path $root|Out-Null
$logs=Join-Path $root 'evidence';$tmp=Join-Path $root 'tmp';$private=Join-Path $root 'private'
New-Item -ItemType Directory -Path $logs,$tmp,$private|Out-Null
$env:TEMP=$tmp;$env:TMP=$tmp
function Evidence([string]$line){Add-Content -LiteralPath (Join-Path $logs 'run-status.txt') -Value $line -Encoding UTF8;Write-Output $line}
$keys=@('OPENLIST_STANDALONE_API_QA_POSTGRES','OPENLIST_TEST_EMPTY_POSTGRES','OPENLIST_STANDALONE_FOUNDATION_POSTGRES','OPENLIST_STANDALONE_REHEARSAL_POSTGRES','OPENLIST_STANDALONE_REHEARSAL_EVIDENCE_DIR','OPENLIST_STANDALONE_FOUNDATION_EVIDENCE_DIR','OPENLIST_STANDALONE_UI_EDGE_SCRIPT','OPENLIST_PRIMARY_METADATA_EDGE_SCRIPT','OPENLIST_STANDALONE_FULL_EDGE_SCRIPT','OpenList__Database__Type','OpenList__Database__DBFile','OpenList__Database__Host','OpenList__Database__Port','OpenList__Database__Name','OpenList__Database__User','OpenList__Database__Password','OpenList__Plugins__DataDirectory','OpenList__Plugins__PreinstalledDirectory','OpenList__Plugins__SkipExternal','OpenList__Proxy','OpenList__JwtSecret','OpenList__AdminPassword','OpenList__Database__TablePrefix','PGHOST','PGHOSTADDR','PGPORT','PGDATABASE','PGUSER','PGPASSWORD','PGPASSFILE','PGSERVICE','PGSERVICEFILE','PGOPTIONS','PGSSLMODE','PGAPPNAME','PGCHANNELBINDING')
function Clear-Env {
 foreach($k in $keys){Remove-Item -LiteralPath ('Env:'+$k) -ErrorAction SilentlyContinue;if($null -ne [Environment]::GetEnvironmentVariable($k,'Process')){throw ('QA variable not removed: '+$k)}}
 $env:OpenList__Database__Type='sqlite';$env:OpenList__Database__TablePrefix='x_';$env:OpenList__Plugins__SkipExternal='true';$env:OpenList__Log__Enable='false';$env:OpenList__FTP__Enable='false';$env:OpenList__SFTP__Enable='false';$env:OpenList__DistDir=(Resolve-Path -LiteralPath 'frontend').Path
}
function Redact([string]$src,[string]$dst,[string[]]$secrets){
 $s=[IO.File]::ReadAllText($src);foreach($value in $secrets){if(-not [string]::IsNullOrWhiteSpace($value)){$s=$s.Replace($value,'[synthetic credential redacted]')}}
 [IO.File]::WriteAllText($dst,$s,[Text.UTF8Encoding]::new($false));Remove-Item -LiteralPath $src;return $s
}
function Contract($case,[string[]]$secrets){
 $raw=Join-Path $private ($case[0]+'.raw.log');$safe=Join-Path $logs ($case[0]+'.log')
 $filter='/*/*/'+$case[1]+'/'+$case[2]+'*'
 & dotnet $script:runner --treenode-filter $filter --maximum-parallel-tests 1 *> $raw
 $rc=$LASTEXITCODE
 $s=Redact $raw $safe $secrets
 $numbers=@([regex]::Matches($s,'(?m)^\s*[^:\r\n]+:\s*(\d+)\s*\r?$')|Select-Object -Last 4|ForEach-Object{[int]$_.Groups[1].Value})
 Evidence ($case[0]+' exit='+$rc+' summary='+($numbers -join ',')+' expected='+$case[3])
 if($rc -ne 0 -or $numbers.Count -ne 4 -or $numbers[0] -ne $case[3] -or $numbers[1] -ne 0 -or $numbers[2] -ne $case[3] -or $numbers[3] -ne 0){throw ('Contract failed or expected case count absent: '+$case[0])}
}
Clear-Env
Evidence ('QA root '+$root);Evidence ('exact HEAD '+(git rev-parse HEAD));Evidence ('exact tree '+(git rev-parse 'HEAD^{tree}'))
foreach($f in $sourceFiles){Evidence ('source SHA256 '+(Get-FileHash -LiteralPath $f).Hash+' '+$f)}
# The B1.3b0 product assembly was compiled and verified before this QA-only
# fixture change. Rebuild only the test project when the exclusive SQLite
# phase is explicitly approved; do not replace the product assemblies.
if($Phase -eq 'Sqlite'){
 $build=Join-Path $logs 'sqlite-test-build.log'
 & dotnet build tests/OpenList.Tests/OpenList.Tests.csproj -c Release --no-restore -m:1 '-p:UseSharedCompilation=false' '-p:BuildInParallel=false' '-p:RunAnalyzers=false' '-p:BuildProjectReferences=false' *> $build
 if($LASTEXITCODE -ne 0){throw 'QA-only test build failed; see evidence.'}
 if((Get-PSDrive G).Free -lt 3GB){throw 'G volume below safety threshold.'}
}
$script:runner=(Resolve-Path -LiteralPath 'tests\OpenList.Tests\bin\Release\net10.0\OpenList.Tests.dll').Path
Evidence ('test runner SHA256 '+(Get-FileHash -LiteralPath $runner).Hash)
foreach($name in $assemblyNames){$a=Join-Path (Split-Path -Parent $runner) $name;if(Test-Path -LiteralPath $a){Evidence ('assembly SHA256 '+(Get-FileHash -LiteralPath $a).Hash+' '+$name)}}
if($Phase -eq 'Sqlite'){foreach($case in $rel){Clear-Env;Contract $case @()};Evidence 'B1.3b0 SQLite one exact cases done. No PG started.';return}
# Explicit Postgres phase. Never execute concurrently with another QA PG.
$zip='C:\Users\hiyan\FenbiQA-PG17.12-20270101-a2f8eef\postgresql-17.12-4-windows-x64-binaries.zip'
$zipSha='A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08'
if((Resolve-Path -LiteralPath $bin).Path -ne $bin -or (Get-FileHash -LiteralPath $zip).Hash -ne $zipSha){throw 'Portable tool archive or directory mismatch.'}
$ver=& (Join-Path $bin 'postgres.exe') --version
if($ver -ne 'postgres (PostgreSQL) 17.12'){throw 'Unexpected portable server version.'}
Evidence ('official portable archive SHA256 '+$zipSha+'; '+$ver)
$port=0
for($i=0;$i -lt 32;$i++){
 $p=[Security.Cryptography.RandomNumberGenerator]::GetInt32(49152,65536)
 $l=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,$p)
 try{$l.Start();$port=$p}catch [Net.Sockets.SocketException] {}finally{$l.Stop()}
 if($port -ne 0){break}
}
if($port -eq 0){throw 'No independently available high loopback port.'}
$data=Join-Path $root 'pgdata';$serverLog=Join-Path $private 'postgres-server.raw.log';$pidFile=Join-Path $data 'postmaster.pid'
$admin='standalone_bootstrap_'+[Guid]::NewGuid().ToString('N')
function Secret {return [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))}
$adminSecret=Secret;$allSecrets=[Collections.Generic.List[string]]::new();$allSecrets.Add($adminSecret);$pw=Join-Path $private 'init-password.txt'
[IO.File]::WriteAllText($pw,$adminSecret+[Environment]::NewLine,[Text.UTF8Encoding]::new($false))
function Tool([string]$exe,[string[]]$arguments,[string]$tag,[string[]]$secrets){
 $out=Join-Path $private ($tag+'.stdout.raw');$err=Join-Path $private ($tag+'.stderr.raw')
 $p=Start-Process -FilePath (Join-Path $bin $exe) -ArgumentList $arguments -WorkingDirectory $root -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError $err -PassThru
 # Wait for the known pg_ctl/psql/initdb parent only, never the server descendants.
 if(-not $p.WaitForExit(120000)){if(-not $p.HasExited){$p.Kill()};throw ($tag+' parent timed out; stop any proven own server.')}
 if($tag -eq 'pg-start'){
  # The server may still own inherited stdout/stderr file handles on Windows.
  # Check the pg_ctl parent exit code now, defer all reads/removal until the
  # independently proven own server has stopped.
  if($p.ExitCode -ne 0){throw ($tag+' failed '+$p.ExitCode+'; raw evidence retained.')}
  return ''
 }
 $stdout=Redact $out (Join-Path $logs ($tag+'.stdout.log')) $secrets
 $null=Redact $err (Join-Path $logs ($tag+'.stderr.log')) $secrets
 if($p.ExitCode -ne 0){throw ($tag+' failed '+$p.ExitCode+'; inspect redacted evidence.')}
 return $stdout.Trim()
}
function Owned-Pid {
 if(-not (Test-Path -LiteralPath $pidFile)){return $null}
 $rows=Get-Content -LiteralPath $pidFile;$id=0
 if($rows.Count -lt 4 -or -not [int]::TryParse($rows[0],[ref]$id) -or $id -le 0 -or $rows[1].Replace('/','\') -ne $data -or [int]$rows[3] -ne $port){throw 'Refusing to stop an unproven PostgreSQL PID/endpoint.'}
 $p=Get-Process -Id $id -ErrorAction SilentlyContinue
 if($null -eq $p -or $p.ProcessName -ne 'postgres' -or $p.Path -ne (Join-Path $bin 'postgres.exe')){throw 'Own PID not an observed exact portable postgres process.'}
 return $id
}
function Port-Refused([int]$n){
 $c=[Net.Sockets.TcpClient]::new()
 try{$t=$c.ConnectAsync('127.0.0.1',$n);if(-not $t.Wait(12000)){return $false};return $false}
 catch{$problem=$_.Exception;while($null -ne $problem.InnerException){$problem=$problem.InnerException};return $problem -is [Net.Sockets.SocketException] -and $problem.SocketErrorCode -eq [Net.Sockets.SocketError]::ConnectionRefused}
 finally{$c.Dispose()}
}
function Psql([string]$db,[string]$role,[string]$secret,[string]$file,[string]$tag,[string[]]$secrets){
 $env:PGPASSWORD=$secret
 try{return Tool 'psql.exe' @('-X','-w','-v','ON_ERROR_STOP=1','-qAt','-h','127.0.0.1','-p',"$port",'-U',$role,'-d',$db,'-f',$file) $tag $secrets}
 finally{Remove-Item -LiteralPath 'Env:PGPASSWORD' -ErrorAction SilentlyContinue}
}
$started=$false;$ownPid=$null
try {
 Tool 'initdb.exe' @('-D',$data,'-U',$admin,'--encoding=UTF8','--locale=C','--auth=scram-sha-256','--pwfile',$pw) 'initdb' @($adminSecret)|Out-Null
 Remove-Item -LiteralPath $pw
 $config=Join-Path $data 'postgresql.conf'
 Add-Content -LiteralPath $config -Encoding ASCII -Value @("listen_addresses = '127.0.0.1'","port = $port","unix_socket_directories = ''","password_encryption = 'scram-sha-256'","log_connections = off")
 $hba=Join-Path $data 'pg_hba.conf';[IO.File]::WriteAllText($hba,"host all all 127.0.0.1/32 scram-sha-256"+[Environment]::NewLine,[Text.ASCIIEncoding]::new())
 Evidence ('own config 127.0.0.1 port '+$port+'; empty unix_socket_directories; only loopback SCRAM')
 Evidence ('own postgresql.conf SHA256 '+(Get-FileHash -LiteralPath $config).Hash);Evidence ('own pg_hba.conf SHA256 '+(Get-FileHash -LiteralPath $hba).Hash)
 $started=$true
 Tool 'pg_ctl.exe' @('start','-D',$data,'-l',$serverLog,'-w','-t','30') 'pg-start' @($adminSecret)|Out-Null
 $ownPid=Owned-Pid;if($null -eq $ownPid){throw 'No proven own PG PID.'};Evidence ('own PID '+$ownPid+' port '+$port)
 $startupFile=[IO.File]::Open($serverLog,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
 try{$startupReader=[IO.StreamReader]::new($startupFile);try{$startup=$startupReader.ReadToEnd()}finally{$startupReader.Dispose()}}finally{$startupFile.Dispose()}
 $listenLines=@($startup -split "\r?\n"|Where-Object{$_ -match 'listening on'})
 if($listenLines.Count -ne 1 -or $listenLines[0] -notmatch ('listening on IPv4 address "127\.0\.0\.1".*port '+$port)){throw 'Own startup log does not prove exclusive IPv4 loopback/no Unix socket.'}
 Evidence 'own startup log: exactly one IPv4 127.0.0.1 endpoint; no Unix socket listener.'
 $lockFile=Join-Path $private 'cluster-restrict-connect.sql'
 [IO.File]::WriteAllText($lockFile,"REVOKE CONNECT ON DATABASE postgres FROM PUBLIC; REVOKE CONNECT ON DATABASE template1 FROM PUBLIC;",[Text.UTF8Encoding]::new($false))
 Psql 'postgres' $admin $adminSecret $lockFile 'cluster-restrict-connect' @($adminSecret)|Out-Null
 foreach($case in $rel){
  Clear-Env
  $name='standalone_qa_'+[Guid]::NewGuid().ToString('N');$secret=Secret;$allSecrets.Add($secret)
  # Non-superuser independent DB owner. Parameterized cases retain their own existing schema fixture.
  $sql=Join-Path $private ($case[0]+'-create.sql')
  $ddl="CREATE ROLE $name LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD '$secret';"+[Environment]::NewLine+"CREATE DATABASE $name OWNER $name TEMPLATE template0;"+[Environment]::NewLine+"REVOKE CONNECT ON DATABASE $name FROM PUBLIC;"+[Environment]::NewLine
  [IO.File]::WriteAllText($sql,$ddl,[Text.UTF8Encoding]::new($false))
  try{Psql 'postgres' $admin $adminSecret $sql ($case[0]+'-create') @($secret,$adminSecret)|Out-Null}finally{Remove-Item -LiteralPath $sql -ErrorAction SilentlyContinue}
  $proofFile=Join-Path $private ($case[0]+'-proof.sql')
  $proofSql="SELECT current_database(),current_user,host(inet_server_addr()),inet_server_port(),current_schema(),pg_get_userbyid(d.datdba)=current_user,r.rolcanlogin AND NOT (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls) AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member=r.oid),NOT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public') FROM pg_database d JOIN pg_roles r ON r.rolname=current_user WHERE d.datname=current_database();"
  [IO.File]::WriteAllText($proofFile,$proofSql,[Text.UTF8Encoding]::new($false))
  $proof=Psql $name $name $secret $proofFile ($case[0]+'-proof') @($secret,$adminSecret)
  if($proof -ne "$name|$name|127.0.0.1|$port|public|t|t|t"){throw ('Independent DB/role/empty proof mismatch: '+$case[0])}
  Evidence ($case[0]+' independent DB/role/owner/empty/loopback proof PASS')
  $conn="Host=127.0.0.1;Port=$port;Database=$name;Username=$name;Password=$secret"
  switch($case[4]){
   'api' {$env:OPENLIST_STANDALONE_API_QA_POSTGRES=$conn;$env:OpenList__Database__Type='postgres';$env:OpenList__Database__Host='127.0.0.1';$env:OpenList__Database__Port="$port";$env:OpenList__Database__Name=$name;$env:OpenList__Database__User=$name;$env:OpenList__Database__Password=$secret}
   'foundation' {$env:OPENLIST_STANDALONE_FOUNDATION_POSTGRES=$conn;$e=Join-Path $tmp ('openlist-origin-foundation-'+$case[0]);New-Item -ItemType Directory -Path $e|Out-Null;$env:OPENLIST_STANDALONE_FOUNDATION_EVIDENCE_DIR=$e}
   'rehearsal' {$env:OPENLIST_STANDALONE_REHEARSAL_POSTGRES=$conn;$e=Join-Path $tmp ('openlist-standalone-'+$case[0]);New-Item -ItemType Directory -Path $e|Out-Null;$env:OPENLIST_STANDALONE_REHEARSAL_EVIDENCE_DIR=$e}
   'general' {$env:OPENLIST_TEST_EMPTY_POSTGRES=$conn}
   default {throw 'Unknown contract kind.'}
  }
  try{Contract $case @($secret,$adminSecret,$conn)}finally{Clear-Env}
 }
 Evidence 'B1.3b0 Postgres one exact real atomic poster contracts done.'
} catch {
 # Preserve the original phase exception separately from the shutdown proof.
 # Never emit any synthetic password or connection string from an exception.
 $message=$_.Exception.GetType().FullName+': '+$_.Exception.Message
 foreach($secretValue in $allSecrets){if(-not [string]::IsNullOrWhiteSpace($secretValue)){$message=$message.Replace($secretValue,'[synthetic credential redacted]')}}
 Evidence ('original phase failure: '+$message)
 throw 'PG QA phase failed; inspect the redacted original phase failure above.'
} finally {
 try {
  if($started -and (Test-Path -LiteralPath $pidFile)){
    $ownPid=Owned-Pid;Tool 'pg_ctl.exe' @('stop','-D',$data,'-m','fast','-w','-t','30') 'pg-stop' @($adminSecret)|Out-Null
    if(Test-Path -LiteralPath $pidFile){throw 'Own postmaster.pid still exists.'}
    if(Get-Process -Id $ownPid -ErrorAction SilentlyContinue){throw 'Own postgres PID did not exit.'}
  }
  if($started){
   $listenerPattern='127\.0\.0\.1:'+ $port + '\s+.*LISTENING'
   $listeners=@(netstat -ano -p tcp | Select-String -Pattern $listenerPattern)
   if((Test-Path -LiteralPath $pidFile) -or $listeners.Count -ne 0 -or -not (Port-Refused $port)){throw 'Own QA endpoint closure not proven.'}
   Evidence ('own PG stopped; no postmaster.pid; exact listener count 0; port '+$port+' refused.')
  }
  foreach($stream in @('stdout','stderr')){
   $rawStart=Join-Path $private ('pg-start.'+$stream+'.raw')
   if(Test-Path -LiteralPath $rawStart){$null=Redact $rawStart (Join-Path $logs ('pg-start.'+$stream+'.log')) $allSecrets.ToArray()}
  }
  if(Test-Path -LiteralPath $serverLog){$null=Redact $serverLog (Join-Path $logs 'postgres-server.log') $allSecrets.ToArray()}
 } finally {
  if(Test-Path -LiteralPath $pw){Remove-Item -LiteralPath $pw}
  Clear-Env
 }
}
