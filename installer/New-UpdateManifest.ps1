#requires -Version 7.4
# Keep the DPAPI-protected RSA key outside the checkout. This script never publishes files.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$KeyPath,
    [Parameter(Mandatory)][string]$Notes,
    [ValidateSet("stable","beta")][string]$Channel="stable",
    [string]$MinVersion="1.2.13",
    [DateTimeOffset]$PublishedAt=[DateTimeOffset]::UtcNow,
    [DateTimeOffset]$ExpiresAt=$PublishedAt.AddDays(7),
    [string]$ForceMaxVersion,
    [switch]$Force
)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
[xml]$project=[IO.File]::ReadAllText("$root\CloudLitePlayer\CloudLitePlayer.csproj")
$props=$project.Project.PropertyGroup | Select-Object -First 1
$version=[string]$props.Version
$repo=[string]$props.UpdateRepository
$file=Get-Item -LiteralPath "$root\dist\PureTune-$version-Setup-x64.exe"
$auth=Get-AuthenticodeSignature -LiteralPath $file.FullName
$projectSignature=$auth.Status -eq 'NotSigned'
if(!$projectSignature -and ($auth.Status -ne 'Valid' -or $auth.SignatureType -ne 'Authenticode')){
    throw 'Invalid Windows signature. Rebuild the installer before publishing.'
}
if($projectSignature -and [version]$MinVersion -lt [version]'1.2.13'){
    throw 'Project signatures require client v1.2.13 or later.'
}
if($file.VersionInfo.FileVersion -ne "$version.0" -or [version]$version -lt [version]$MinVersion){ throw 'Version does not match.' }
if($Notes.Length -gt 16000){throw 'Notes too long'}
# Keep the file read-locked until both signatures have been produced.
$locked=[IO.File]::OpenRead($file.FullName)
try {
    $packageHash=[Security.Cryptography.SHA256]::HashData($locked)
    $manifest=[ordered]@{
        version=$version;channel=$Channel;publishedAt=$PublishedAt.ToUniversalTime().ToString("o");notes=$Notes
        installerUrl="https://github.com/$repo/releases/download/v$version/$($file.Name)"
        sha256=[Convert]::ToHexString($packageHash).ToLowerInvariant();size=$locked.Length;minVersion=$MinVersion;force=$Force.IsPresent
    }
    if ($Force) {
        if ($ExpiresAt -le [DateTimeOffset]::UtcNow -or $ExpiresAt -le $PublishedAt -or $ExpiresAt -gt $PublishedAt.AddDays(30) -or
            $ForceMaxVersion -notmatch '^\d{1,5}(\.\d{1,5}){2,3}$' -or [version]$ForceMaxVersion -lt [version]$version) {
            throw 'Provide a valid -ForceMaxVersion and an expiry within 30 days of publication.'
        }
        $manifest.expiresAt=$ExpiresAt.ToUniversalTime().ToString("o")
        $manifest.forceMaxVersion=$ForceMaxVersion
    }
    $json=[Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json))
    $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($json)).ToLowerInvariant()
    $rsa=[Security.Cryptography.RSA]::Create()
    $secret=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes((Resolve-Path $KeyPath).Path),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
    try{
        $read=0
        $rsa.ImportPkcs8PrivateKey($secret,[ref]$read)
        $publicKey=[Convert]::ToBase64String($rsa.ExportSubjectPublicKeyInfo())
        if(![IO.File]::ReadAllText("$root\CloudLitePlayer\Services\UpdateConfig.cs").Contains($publicKey)){throw 'Signing key does not match the client.'}
        if($projectSignature){
            # Pin the project's SPKI in the signed manifest. Older clients can
            # read this feed but will direct the user to the full installer.
            $pin=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($rsa.ExportSubjectPublicKeyInfo())).ToLowerInvariant()
            $signature=$rsa.SignHash($packageHash,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
            [IO.File]::WriteAllBytes("$($file.FullName).sig",$signature)
            Write-Output "Upload $($file.Name).sig alongside $($file.Name)"
        }else{
            $pin=$auth.SignerCertificate.GetCertHashString('SHA256').ToLowerInvariant()
        }
        $message=[Text.Encoding]::ASCII.GetBytes("PureTune/v1`n$hash`n$pin")
        $signature=$rsa.SignData($message,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $name=if($Channel -eq 'beta'){'update-beta.json'}else{'update.json'}
        [IO.File]::WriteAllBytes("$root\$name",$json)
        [IO.File]::WriteAllText("$root\$name.sig",([ordered]@{sha256=$hash;signerSha256=$pin;signature=[Convert]::ToBase64String($signature)} | ConvertTo-Json))
        Write-Output "$name and $name.sig ready for $repo v$version"
    }finally{
        [Array]::Clear($secret,0,$secret.Length)
        $rsa.Dispose()
    }
}finally{
    $locked.Dispose()
}
