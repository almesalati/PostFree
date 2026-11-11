# Test keys for docker/sshd in artifacts/sshd, all encrypted with the passphrase "postfree": OpenSSH ed25519, OpenSSH RSA,
# PEM RSA and PKCS#8 RSA. Their public halves go to authorized_keys, which both servers read.
$dir = Join-Path $PSScriptRoot '../../artifacts/sshd'
New-Item -ItemType Directory -Force $dir | Out-Null
$keys = @{ 'id_ed25519' = @('-t', 'ed25519'); 'id_rsa' = @('-t', 'rsa', '-b', '3072'); 'id_rsa_pem' = @('-t', 'rsa', '-b', '3072', '-m', 'PEM'); 'id_rsa_pkcs8' = @('-t', 'rsa', '-b', '3072', '-m', 'PKCS8') }
foreach ($name in $keys.Keys) {
    $file = Join-Path $dir $name
    if (-not (Test-Path $file)) { ssh-keygen -q @($keys[$name]) -N postfree -C "postfree-test-$name" -f $file }
}
# The servers' host key: kept here so rebuilding the image doesn't change it (clients would warn that it changed).
New-Item -ItemType Directory -Force (Join-Path $dir 'host') | Out-Null
$hostKey = Join-Path $dir 'host/ssh_host_ed25519_key'
if (-not (Test-Path $hostKey)) { ssh-keygen -q -t ed25519 -N '' -C postfree-sshd -f $hostKey }
[IO.File]::WriteAllText((Join-Path $dir 'authorized_keys'), ((Get-Content (Join-Path $dir '*.pub')) -join "`n") + "`n") # LF: sshd reads it in Linux
Write-Output "Keys in $((Resolve-Path $dir).Path) (passphrase: postfree)"
