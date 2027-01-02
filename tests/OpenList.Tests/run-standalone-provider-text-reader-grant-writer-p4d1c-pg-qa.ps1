# Default Plan is read-only; run Postgres only in a coordinator-approved exclusive window.
[CmdletBinding()]
param([ValidateSet('Plan','Postgres')][string]$Phase='Plan')
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$tree='C:\Users\hiyan\OpenList.Net-provider-mixed-20270102'
$qa='C:\Users\hiyan\OpenList-p4d1c-win-qa-ee47caa'
$code='ee47caa3a6392ee6cebf78b7a66d5eda9c197ca8'
$bin='C:\Users\hiyan\FenbiQA-PG17.12-20270101-a2f8eef\portable\pgsql\bin'
$zip='C:\Users\hiyan\FenbiQA-PG17.12-20270101-a2f8eef\postgresql-17.12-4-windows-x64-binaries.zip'
$zipSha='A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08'
$cases=@(
 @('provider-reader-writer-1','Provider_reader_writer_real_allow_independent_admin_target_and_restart_persistence'),
 @('provider-reader-writer-2','Provider_reader_writer_real_revoke_stale_account_and_library_then_explicit_regrant'),
 @('provider-reader-writer-3','Provider_reader_writer_real_nonce_cancel_scope_stale_and_foreign_store_refused'),
 @('provider-reader-writer-4','Provider_reader_writer_real_atomic_initial_rollback_no_reapply'),
 @('provider-reader-writer-5','Provider_reader_writer_real_atomic_revoke_rollback_prior_allow_preserved'),
 @('provider-reader-writer-6','Provider_reader_writer_real_cancel_after_actual_commit_no_reapply'),
 @('provider-reader-writer-7','Provider_reader_writer_real_unknown_allow_commit_no_reapply'),
 @('provider-reader-writer-8','Provider_reader_writer_real_unknown_revoke_commit_no_reapply'),
 @('provider-reader-writer-9','Provider_reader_writer_real_postcommit_changed_target_readback_refuses_success')
)
$assemblyHashes=[ordered]@{
 'OpenList.Tests.dll'='B3FEE0DBA4106D36C5578125E2EC480696153D1E1BD62D2F14966BDC18CC14FC'
 'OpenList.Media.Domain.dll'='DF3797667A3E08C72B0EF7D854BD8CEE6506FD57E8C4E57FCA0DE118C7BC53AF'
 'OpenList.Infrastructure.dll'='912ACEFE33F62BC880318CE2F0D385AC9F23F3C991A5FCCF7061C057C1F7F51F'
 'OpenList.Server.dll'='43806A5E7D83AF8AA4C6A1F89A62F587B17A4B42E91B8DBE83354D0BF7D45269'
 'OpenList.Media.dll'='F433EE031CE30FC33F0C7234A536FD1D4296FD0CAFD0FC7EC6752BC9DBA3811D'
 'OpenList.Migrations.Sqlite.dll'='00E4F0B4E9B483990E0B5B10B77A5CF376CC45C0C55FDD333637C9E78682585D'
 'OpenList.Migrations.Postgres.dll'='784AE263B3DD1FB67A1C790B10A0F520A6AEA0F6FF676C4598102CABE95EA553'
}
if($Phase -eq 'Plan'){
 foreach($case in $cases){Write-Output (($case -join ' | ')+' | real PG17.12 | fresh independent cluster/role/db')}
 return
}
if((Resolve-Path -LiteralPath .).Path -ne $tree -or (git branch --show-current) -ne 'work/standalone-provider-mixed-20270102'){
 throw 'Unexpected worktree or branch.'
}
if(git status --porcelain){throw 'PG QA requires a committed clean candidate.'}
$allowed=@('docs/media-resource-plugins/standalone-provider-text-reader-grant-writer-p4d1c.md','tests/OpenList.Tests/run-standalone-provider-text-reader-grant-writer-p4d1c-pg-qa.ps1')
$changed=@(git diff --name-only $code HEAD)
if($LASTEXITCODE -ne 0 -or @($changed|Where-Object {$allowed -notcontains $_}).Count -ne 0){
 throw 'Actual product/test source differs from accepted SQLite code.'
}
if((Get-PSDrive C).Free -lt 5GB){throw 'C volume below safety threshold.'}
if((Resolve-Path -LiteralPath $qa).Path -ne $qa -or ((Get-Item -LiteralPath $qa).Attributes -band [IO.FileAttributes]::ReparsePoint)){
 throw 'SQLite evidence path mismatch.'
}
if((Get-FileHash -LiteralPath (Join-Path $qa 'run-status.txt')).Hash -ne '90FA2ED40B7FEE936A13F9F8614677B135FFADA48FFFF42C28F3B35827995472' -or
   (Get-FileHash -LiteralPath (Join-Path $qa 'build.log')).Hash -ne '86972AFA46B2F004E626BFAC2BBE764C41C6D3451297CC11C33F784237C7ABC9'){
 throw 'Actual SQLite acceptance/build evidence mismatch.'
}
$runnerDirectory=Join-Path $tree 'tests\OpenList.Tests\bin\Release\net10.0'
foreach($entry in $assemblyHashes.GetEnumerator()){
 $file=Join-Path $runnerDirectory $entry.Key
 if(!(Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file).Hash -ne $entry.Value){
  throw ('Same accepted actual assembly proof missing: '+$entry.Key)
 }
}
$runner=Join-Path $runnerDirectory 'OpenList.Tests.dll'
$dotnet=(Get-Command dotnet -CommandType Application).Source
if((& $dotnet --version) -ne '10.0.405'){throw 'SDK differs from accepted SQLite SDK.'}
if((Resolve-Path -LiteralPath $bin).Path -ne $bin -or (Get-FileHash -LiteralPath $zip).Hash -ne $zipSha){
 throw 'Portable tool archive or directory mismatch.'
}
$ver=& (Join-Path $bin 'postgres.exe') --version
if($ver -ne 'postgres (PostgreSQL) 17.12'){throw 'Unexpected portable server version.'}

$root=Join-Path 'C:\Users\hiyan' ('OpenListQA-P4d1c-PG-'+[guid]::NewGuid().ToString('N'))
if(Test-Path -LiteralPath $root){throw 'Existing PG QA root.'}
New-Item -ItemType Directory -Path $root|Out-Null
if((Resolve-Path -LiteralPath $root).Path -ne $root -or ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected PG QA root.'}
$summary=Join-Path $root 'run-status.txt'
function Evidence([string]$line){
 Add-Content -LiteralPath $summary -Value $line -Encoding UTF8; Write-Output $line
}
$keys=@('OPENLIST_STANDALONE_API_QA_POSTGRES','OPENLIST_TEST_EMPTY_POSTGRES','OPENLIST_STANDALONE_FOUNDATION_POSTGRES','OPENLIST_STANDALONE_REHEARSAL_POSTGRES','OPENLIST_STANDALONE_REHEARSAL_EVIDENCE_DIR','OPENLIST_STANDALONE_FOUNDATION_EVIDENCE_DIR','OPENLIST_STANDALONE_UI_EDGE_SCRIPT','OPENLIST_PRIMARY_METADATA_EDGE_SCRIPT','OPENLIST_STANDALONE_FULL_EDGE_SCRIPT','OpenList__Database__Type','OpenList__Database__DBFile','OpenList__Database__Host','OpenList__Database__Port','OpenList__Database__Name','OpenList__Database__User','OpenList__Database__Password','OpenList__Plugins__DataDirectory','OpenList__Plugins__PreinstalledDirectory','OpenList__Plugins__SkipExternal','OpenList__Proxy','OpenList__JwtSecret','OpenList__AdminUsername','OpenList__AdminPassword','OpenList__Database__TablePrefix','PGHOST','PGHOSTADDR','PGPORT','PGDATABASE','PGUSER','PGPASSWORD','PGPASSFILE','PGSERVICE','PGSERVICEFILE','PGOPTIONS','PGSSLMODE','PGAPPNAME','PGCHANNELBINDING','PGDATA','PGSSLCERT','PGSSLKEY','PGSSLROOTCERT','PGSSLCRL','PGSSLCRLDIR','PGSSLCERTMODE','PGSSLMINPROTOCOLVERSION','PGSSLMAXPROTOCOLVERSION','PGSSLNEGOTIATION','PGREQUIRESSL','PGKRBSRVNAME','PGGSSLIB','PGGSSENCMODE','PGTARGETSESSIONATTRS','PGCONNECT_TIMEOUT','PGREQUIREAUTH','PGLOADBALANCEHOSTS','PGCLIENTENCODING','PGSYSCONFDIR','ASPNETCORE_URLS','DOTNET_URLS','ASPNETCORE_HTTP_PORTS','ASPNETCORE_HTTPS_PORTS','URLS','HTTP_PORTS','HTTPS_PORTS')
function Clear-Env {
 foreach($key in $keys){
  Remove-Item -LiteralPath ('Env:'+$key) -ErrorAction SilentlyContinue
  if((Test-Path -LiteralPath ('Env:'+$key)) -or $null -ne [Environment]::GetEnvironmentVariable($key,'Process')){
   throw ('Process-only QA variable not removed: '+$key)
  }
 }
}
function New-Secret {return [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))}
function Safe-Text([string]$value,[string[]]$secrets){
 foreach($secret in $secrets){
  if(-not [string]::IsNullOrWhiteSpace($secret)){$value=$value.Replace($secret,'[synthetic credential redacted]')}
 }
 return $value
}
function Redact([string]$src,[string]$dest,[string[]]$secrets){
 if(!(Test-Path -LiteralPath $src)){throw 'Expected raw synthetic process log missing.'}
 $value=Safe-Text ([IO.File]::ReadAllText($src)) $secrets
 [IO.File]::WriteAllText($dest,$value,[Text.UTF8Encoding]::new($false))
 Remove-Item -LiteralPath $src
 return $value
}
function Remove-OwnedTree([string]$target,[string]$parent){
 if(!(Test-Path -LiteralPath $target)){return}
 if((Resolve-Path -LiteralPath $parent).Path -ne $parent -or
    (Resolve-Path -LiteralPath $target).Path -ne $target -or
    !$target.StartsWith($parent+'\',[StringComparison]::OrdinalIgnoreCase) -or
    ((Get-Item -LiteralPath $target).Attributes -band [IO.FileAttributes]::ReparsePoint)){
  throw 'Refusing unsafe synthetic fixture cleanup path.'
 }
 if(@(Get-ChildItem -LiteralPath $target -Recurse -Force|Where-Object {$_.Attributes -band [IO.FileAttributes]::ReparsePoint}).Count -gt 0){
  throw 'Refusing cleanup through reparse point.'
 }
 Remove-Item -LiteralPath $target -Recurse -Force
 if(Test-Path -LiteralPath $target){throw 'Synthetic fixture cleanup incomplete.'}
}
function Port-Refused([int]$port){
 $client=[Net.Sockets.TcpClient]::new()
 try{$task=$client.ConnectAsync('127.0.0.1',$port);if(-not $task.Wait(12000)){return $false};return $false}
 catch{$problem=$_.Exception;while($null -ne $problem.InnerException){$problem=$problem.InnerException};return $problem -is [Net.Sockets.SocketException] -and $problem.SocketErrorCode -eq [Net.Sockets.SocketError]::ConnectionRefused}
 finally{$client.Dispose()}
}
function New-Port {
 for($i=0;$i -lt 32;$i++){
  $candidate=[Security.Cryptography.RandomNumberGenerator]::GetInt32(49152,65536)
  $listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,$candidate)
  try{$listener.Start();return $candidate}catch [Net.Sockets.SocketException]{}finally{$listener.Stop()}
 }
 throw 'No independently available high loopback port.'
}
function Invoke-Child([string]$exe,[string[]]$arguments,[string]$tag,[int]$seconds=120,[switch]$deferLogs){
 $out=Join-Path $private ($tag+'.stdout.raw');$err=Join-Path $private ($tag+'.stderr.raw')
 if((Test-Path -LiteralPath $out) -or (Test-Path -LiteralPath $err)){throw 'Synthetic process output already exists.'}
 $child=Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory $caseRoot -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError $err -PassThru
 $childPid=$child.Id;$childStart=$child.StartTime
 if(!$child.WaitForExit($seconds*1000)){
  # Only the exact owned child parent, never a general process name or PID alone.
  $same=Get-Process -Id $childPid -ErrorAction SilentlyContinue
  if($null -ne $same -and $same.StartTime -eq $childStart -and $same.Path -eq $exe){$child.Kill();$null=$child.WaitForExit(15000)}
  throw ($tag+' child parent timed out; independent closure must be proven.')
 }
 if($deferLogs){
  # On Windows the postgres descendants can retain pg_ctl redirection handles.
  if($child.ExitCode -ne 0){throw ($tag+' failed exit='+$child.ExitCode)}
  return ''
 }
 $stdout=Redact $out (Join-Path $logs ($tag+'.stdout.log')) $allSecrets.ToArray()
 $null=Redact $err (Join-Path $logs ($tag+'.stderr.log')) $allSecrets.ToArray()
 if($child.ExitCode -ne 0){throw ($tag+' failed exit='+$child.ExitCode)}
 return $stdout.Trim()
}
function Owned-Pid {
 if(!(Test-Path -LiteralPath $pidFile)){return $null}
 $rows=@(Get-Content -LiteralPath $pidFile);$id=0;$observedPort=0;$startUnix=0L
 if($rows.Count -lt 4 -or ![int]::TryParse($rows[0],[ref]$id) -or $id -le 0 -or
    $rows[1].Replace('/','\') -ne $data -or ![long]::TryParse($rows[2],[ref]$startUnix) -or
    ![int]::TryParse($rows[3],[ref]$observedPort) -or $observedPort -ne $port){
  throw 'Refusing unproven PostgreSQL PID/endpoint.'
 }
 $process=Get-Process -Id $id -ErrorAction SilentlyContinue
 if($null -eq $process -or $process.ProcessName -ne 'postgres' -or $process.Path -ne (Join-Path $bin 'postgres.exe') -or
    [Math]::Abs(([DateTimeOffset]$process.StartTime).ToUnixTimeSeconds()-$startUnix) -gt 10){
  throw 'Own exact PostgreSQL executable/start-time/PID not observed.'
 }
 return $id
}
function Psql([string]$db,[string]$role,[string]$secret,[string]$file,[string]$tag){
 $env:PGPASSWORD=$secret
 try{return Invoke-Child (Join-Path $bin 'psql.exe') @('-X','-w','-v','ON_ERROR_STOP=1','-qAt','-h','127.0.0.1','-p',"$port",'-U',$role,'-d',$db,'-f',$file) $tag}
 finally{Remove-Item -LiteralPath 'Env:PGPASSWORD' -ErrorAction SilentlyContinue;if(Test-Path -LiteralPath 'Env:PGPASSWORD'){throw 'Synthetic PGPASSWORD not removed.'}}
}
function Assert-Endpoint {
 $owned=Owned-Pid
 if($null -eq $owned){throw 'No proven PostgreSQL PID.'}
 $listenerPattern='127\.0\.0\.1:'+ $port + '\s+.*LISTENING\s+'+$owned+'\s*$'
 $listeners=@(netstat -ano -p tcp|Select-String -Pattern $listenerPattern)
 if($listeners.Count -ne 1){throw 'Exact owned IPv4 loopback listener proof absent.'}
 return $owned
}
function Test-Contract([string]$method){
 $filter='/*/*/StandaloneProviderContinuationAtomicApplyTests/'+$method
 $text=Invoke-Child $dotnet @($runner,'--treenode-filter',$filter,'--maximum-parallel-tests','1') 'test' 180
 $numbers=@([regex]::Matches($text,'(?m)^\s*[^:\r\n]+:\s*(\d+)\s*\r?$')|Select-Object -Last 4|ForEach-Object{[int]$_.Groups[1].Value})
 if($numbers.Count -ne 4 -or $numbers[0] -ne 1 -or $numbers[1] -ne 0 -or $numbers[2] -ne 1 -or $numbers[3] -ne 0){
  throw 'Exact real PG case expected total/pass1, fail/skip0.'
 }
 Evidence ($case[0]+' TUnit exit 0; summary='+($numbers -join ','))
}

Evidence ('P4d1c same accepted code object '+$code+'; HEAD '+(git rev-parse HEAD))
Evidence ('portable archive SHA256 '+$zipSha+'; '+$ver)
foreach($entry in $assemblyHashes.GetEnumerator()){Evidence ('same accepted assembly SHA256 '+$entry.Value+' '+$entry.Key)}
foreach($case in $cases){
 Clear-Env
 $caseRoot=Join-Path $root $case[0]
 $logs=Join-Path $caseRoot 'evidence';$tmp=Join-Path $caseRoot 'tmp';$private=Join-Path $caseRoot 'private'
 New-Item -ItemType Directory -Path $caseRoot,$logs,$tmp,$private|Out-Null
 $env:TEMP=$tmp;$env:TMP=$tmp
 $env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
 $env:OpenList__Database__Type='sqlite'
 $env:OpenList__Database__TablePrefix='x_';$env:OpenList__Plugins__SkipExternal='true'
 $env:OpenList__Log__Enable='false';$env:OpenList__FTP__Enable='false';$env:OpenList__SFTP__Enable='false'
 $env:OpenList__DistDir=Join-Path $tree 'frontend';$env:OpenList__TempDir=$tmp
 $data=Join-Path $private 'pgdata'
 $port=New-Port
 $serverLog=Join-Path $private 'postgres-server.raw.log';$pidFile=Join-Path $data 'postmaster.pid'
 $bootstrap='standalone_bootstrap_'+[guid]::NewGuid().ToString('N')
 $name='standalone_qa_'+[guid]::NewGuid().ToString('N')
 $bootstrapSecret=New-Secret;$secret=New-Secret
 $allSecrets=[Collections.Generic.List[string]]::new()
 $allSecrets.Add($bootstrapSecret);$allSecrets.Add($secret)
 $pw=Join-Path $private 'init-password.txt'
 [IO.File]::WriteAllText($pw,$bootstrapSecret+[Environment]::NewLine,[Text.UTF8Encoding]::new($false))
 $startAttempted=$false;$ownPid=$null;$closed=$false;$casePassed=$false
 try{
  $null=Invoke-Child (Join-Path $bin 'initdb.exe') @('-D',$data,'-U',$bootstrap,'--encoding=UTF8','--locale=C','--auth=scram-sha-256','--pwfile',$pw) 'initdb'
  Remove-Item -LiteralPath $pw
  $config=Join-Path $data 'postgresql.conf'
  Add-Content -LiteralPath $config -Encoding ASCII -Value @("listen_addresses = '127.0.0.1'","port = $port","unix_socket_directories = ''","password_encryption = 'scram-sha-256'","log_connections = off")
  $hba=Join-Path $data 'pg_hba.conf'
  [IO.File]::WriteAllText($hba,"host all all 127.0.0.1/32 scram-sha-256"+[Environment]::NewLine,[Text.ASCIIEncoding]::new())
  $startAttempted=$true
  $null=Invoke-Child (Join-Path $bin 'pg_ctl.exe') @('start','-D',$data,'-l',$serverLog,'-w','-t','30') 'pg-start' 120 -deferLogs
  $ownPid=Assert-Endpoint
  $stream=[IO.File]::Open($serverLog,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
  try{$reader=[IO.StreamReader]::new($stream);try{$startup=$reader.ReadToEnd()}finally{$reader.Dispose()}}finally{$stream.Dispose()}
  $listenLines=@($startup -split "\r?\n"|Where-Object {$_ -match 'listening on'})
  if($listenLines.Count -ne 1 -or $listenLines[0] -notmatch ('listening on IPv4 address "127\.0\.0\.1".*port '+$port)){
   throw 'Own startup log does not prove exactly one IPv4 loopback endpoint.'
  }
  Evidence ($case[0]+' fresh owned PGDATA; PID '+$ownPid+' high loopback port '+$port+'; only loopback SCRAM')
  $sql=Join-Path $private 'create.sql'
  $ddl="REVOKE CONNECT ON DATABASE postgres FROM PUBLIC; REVOKE CONNECT ON DATABASE template1 FROM PUBLIC; CREATE ROLE $name LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD '$secret';"+[Environment]::NewLine+"CREATE DATABASE $name OWNER $name TEMPLATE template0; REVOKE CONNECT ON DATABASE $name FROM PUBLIC;"
  [IO.File]::WriteAllText($sql,$ddl,[Text.UTF8Encoding]::new($false))
  try{$null=Psql 'postgres' $bootstrap $bootstrapSecret $sql 'create'}finally{Remove-Item -LiteralPath $sql -ErrorAction SilentlyContinue}
  $proofFile=Join-Path $private 'proof.sql'
  $proof="SELECT current_database(),current_user,host(inet_server_addr()),inet_server_port(),current_schema(),pg_get_userbyid(d.datdba)=current_user,r.rolcanlogin AND NOT (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls) AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member=r.oid),NOT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public') FROM pg_database d JOIN pg_roles r ON r.rolname=current_user WHERE d.datname=current_database();"
  [IO.File]::WriteAllText($proofFile,$proof,[Text.UTF8Encoding]::new($false))
  $answer=Psql $name $name $secret $proofFile 'proof'
  if($answer -ne "$name|$name|127.0.0.1|$port|public|t|t|t"){throw 'Independent limited role/owner/empty DB proof mismatch.'}
  if((Assert-Endpoint) -ne $ownPid){throw 'Owned listener identity changed.'}
  Evidence ($case[0]+' limited independent role/owner/empty actual database and loopback proof PASS')
  $conn="Host=127.0.0.1;Port=$port;Database=$name;Username=$name;Password=$secret"
  $allSecrets.Add($conn)
  $env:OPENLIST_STANDALONE_API_QA_POSTGRES=$conn
  $env:OpenList__Database__Type='postgres';$env:OpenList__Database__Host='127.0.0.1'
  $env:OpenList__Database__Port="$port";$env:OpenList__Database__Name=$name
  $env:OpenList__Database__User=$name;$env:OpenList__Database__Password=$secret
  Test-Contract $case[1]
  $casePassed=$true
 }catch{
  Evidence ($case[0]+' original failure: '+(Safe-Text ($_.Exception.GetType().FullName+': '+$_.Exception.Message) $allSecrets.ToArray()))
  throw 'Exact PG case failed; inspect redacted evidence; no later test.'
 }finally{
  try{
   $envCleanupFailed=$false
   try{Clear-Env}catch{$envCleanupFailed=$true;Evidence ($case[0]+' process-only environment cleanup failed; continue exact own cluster shutdown')}
   if($startAttempted -and (Test-Path -LiteralPath $pidFile)){
    $closing=Owned-Pid
    if($null -ne $ownPid -and $closing -ne $ownPid){throw 'Owned PID changed; refusing shutdown.'}
    $ownPid=$closing
    $null=Invoke-Child (Join-Path $bin 'pg_ctl.exe') @('stop','-D',$data,'-m','fast','-w','-t','30') 'pg-stop'
    if(Test-Path -LiteralPath $pidFile){throw 'Own postmaster.pid still exists.'}
    if(Get-Process -Id $ownPid -ErrorAction SilentlyContinue){throw 'Own PostgreSQL process did not exit.'}
   }
   if($startAttempted){
    $pattern='127\.0\.0\.1:'+$port+'\s+.*LISTENING'
    if((Test-Path -LiteralPath $pidFile) -or @(netstat -ano -p tcp|Select-String -Pattern $pattern).Count -ne 0 -or !(Port-Refused $port)){
     throw 'Own QA endpoint closure not proven; preserve and report, do not touch any other process.'
    }
   }
   $closed=$true
   Evidence ($case[0]+' own cluster closed; postmaster.pid absent; high loopback port '+$port+' refused')
   # Raw output can remain on failed pg_ctl start; preserve sanitized output after exact closure.
   foreach($raw in @(Get-ChildItem -LiteralPath $private -File|Where-Object {$_.Name -match '\.raw(\.log)?$'})){
    $safe=Join-Path $logs ($raw.Name.Replace('.raw','')+'.log')
    $null=Redact $raw.FullName $safe $allSecrets.ToArray()
   }
  }finally{
   if($closed){
    Remove-OwnedTree $tmp $caseRoot
    Remove-OwnedTree $private $caseRoot
    Evidence ($case[0]+' own synthetic temp/PGDATA cleaned; sanitized evidence retained')
   }else{
    Evidence ($case[0]+' closure not proven; private fixture retained; no broad termination or recursive cleanup')
   }
  }
  if($envCleanupFailed){throw 'Process-only environment cleanup could not be proven; no later test.'}
 }
 if(!$casePassed -or !$closed){throw 'Exact isolated PG case incomplete.'}
}
Evidence 'P4d1c PostgreSQL 9/9 exact cases completed; each isolated cluster/role/db closed, no reuse.'
