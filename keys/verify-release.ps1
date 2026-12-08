#Requires -Version 5.1
<#
.SYNOPSIS
Verify an HSM release signature (#2117, ADR-0028).

.DESCRIPTION
An agent-v* or probe-v* release publishes its artifact with a detached signature next to it,
<artifact>.sig: RSA PKCS#1 v1.5 over SHA-256 of the artifact's bytes, made by the release lane with
a private key that lives only in the release-signing environment. This script checks that signature
against the release public key. An HSM server never holds the private key, so a server that was
taken over cannot make anything this script accepts.

The public key is read the way Windows PowerShell 5.1 can read it: the .NET Framework behind it
has no RSA.ImportSubjectPublicKeyInfo, so the SubjectPublicKeyInfo is walked here (a DER structure
of a few elements, RSA only) and handed to RSA.ImportParameters.

.PARAMETER File
The artifact: hsm-agent.exe, or the .deb of the Linux probe.

.PARAMETER Signature
The detached signature, <artifact>.sig.

.PARAMETER PublicKeyPem
The release public key (SubjectPublicKeyInfo PEM). hsm-release-1.pub.pem next to this script when
omitted.

.EXAMPLE
.\verify-release.ps1 -File .\hsm-agent.exe -Signature .\hsm-agent.exe.sig

.NOTES
Exit 0: the signature is the release key's, over exactly these bytes.
Exit 1: anything else (no signature file, another key, other bytes, a malformed file), said on stderr.

On a bundle downloaded from an HSM server, run this BEFORE its install script, from a copy of this
repository rather than from the server (keys/README.md): the server generates the install scripts
it hands out. The install script of a bundle runs this script too, but that copy comes from the
server. It stands between a replaced file and a server whose code is not, not between a machine
and a server that was taken over.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $File,

    [Parameter(Mandatory = $true)]
    [string] $Signature,

    [string] $PublicKeyPem
)

$ErrorActionPreference = 'Stop'

function Stop-Unsigned([string] $Why) {
    [Console]::Error.WriteLine("FAIL: $Why")
    exit 1
}

# The absolute path of a file that is there, or the end of the script.
function Resolve-AnExistingFile([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        Stop-Unsigned "$Path is not a file"
    }
    # Absolute from here on: a .NET call resolves a relative path against the working directory of
    # the process, not against where this shell stands (the cmdlets do).
    (Resolve-Path -LiteralPath $Path).ProviderPath
}

if (-not $PublicKeyPem) {
    $PublicKeyPem = Join-Path (Split-Path -Parent $PSCommandPath) 'hsm-release-1.pub.pem'
}
$PublicKeyPem = Resolve-AnExistingFile $PublicKeyPem
$File = Resolve-AnExistingFile $File
$Signature = Resolve-AnExistingFile $Signature

# One element of a DER structure: its tag, where its content starts and how long it is. A length
# may take more than one byte (a 3072-bit modulus does), in the long form DER gives it.
function Read-DerElement([byte[]] $Der, [int] $At) {
    if ($At -lt 0 -or $At + 2 -gt $Der.Length) {
        throw "it ends inside an element at byte $At"
    }

    $tag = [int] $Der[$At]
    $cursor = $At + 1
    $length = [int] $Der[$cursor]
    $cursor++
    if (($length -band 0x80) -ne 0) {
        $count = $length -band 0x7f
        if ($count -eq 0 -or $count -gt 4 -or $cursor + $count -gt $Der.Length) {
            throw "the length at byte $At is not DER"
        }
        $length = 0
        for ($i = 0; $i -lt $count; $i++) {
            $length = ($length -shl 8) -bor [int] $Der[$cursor]
            $cursor++
        }
        # Four bytes make a length no DER structure of a key has, and a negative one.
        if ($length -lt 0) {
            throw "the length at byte $At is not DER"
        }
    }
    if ($cursor + $length -gt $Der.Length) {
        throw "it ends inside an element at byte $At"
    }

    [pscustomobject]@{ Tag = $tag; Content = $cursor; Length = $length; End = $cursor + $length }
}

function Read-ExpectedElement([byte[]] $Der, [int] $At, [int] $Tag, [string] $What) {
    $element = Read-DerElement $Der $At
    if ($element.Tag -ne $Tag) {
        throw "it is not an RSA public key: $What was expected at byte $At"
    }
    $element
}

# The RSA key of a SubjectPublicKeyInfo, the way .NET Framework takes a public key.
function Read-RsaParameters([byte[]] $Der) {
    # SubjectPublicKeyInfo ::= SEQUENCE { algorithm AlgorithmIdentifier, subjectPublicKey BIT STRING }
    $info = Read-ExpectedElement $Der 0 0x30 'a SubjectPublicKeyInfo'
    if ($info.End -ne $Der.Length) {
        throw "it has $($Der.Length - $info.End) byte(s) after the SubjectPublicKeyInfo"
    }
    $algorithm = Read-ExpectedElement $Der $info.Content 0x30 'an AlgorithmIdentifier'
    $oid = Read-ExpectedElement $Der $algorithm.Content 0x06 'an algorithm OID'
    $rsaEncryption = [byte[]](0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01) # 1.2.840.113549.1.1.1
    if ($oid.Length -ne $rsaEncryption.Length) {
        throw "it is not an RSA public key: the algorithm is not rsaEncryption"
    }
    for ($i = 0; $i -lt $rsaEncryption.Length; $i++) {
        if ($Der[$oid.Content + $i] -ne $rsaEncryption[$i]) {
            throw "it is not an RSA public key: the algorithm is not rsaEncryption"
        }
    }

    $bits = Read-ExpectedElement $Der $algorithm.End 0x03 'a BIT STRING'
    if ($bits.Length -lt 2 -or $Der[$bits.Content] -ne 0) {
        throw "it is not an RSA public key: the BIT STRING is not whole bytes"
    }

    # RSAPublicKey ::= SEQUENCE { modulus INTEGER, publicExponent INTEGER }
    $key = Read-ExpectedElement $Der ($bits.Content + 1) 0x30 'an RSAPublicKey'
    if ($key.End -ne $bits.End) {
        throw "it is not an RSA public key: the RSAPublicKey is not the whole BIT STRING"
    }
    $modulus = Read-ExpectedElement $Der $key.Content 0x02 'the modulus'
    $exponent = Read-ExpectedElement $Der $modulus.End 0x02 'the public exponent'
    if ($exponent.End -ne $key.End -or $modulus.Length -eq 0 -or $exponent.Length -eq 0) {
        throw "it is not an RSA public key: the RSAPublicKey has other elements"
    }

    # DER writes a positive integer whose top bit is set with a leading zero; .NET wants it gone.
    $leadingZero = if ($modulus.Length -gt 1 -and $Der[$modulus.Content] -eq 0) { 1 } else { 0 }
    $parameters = New-Object System.Security.Cryptography.RSAParameters
    $parameters.Modulus = New-Object byte[] ($modulus.Length - $leadingZero)
    $parameters.Exponent = New-Object byte[] $exponent.Length
    [Array]::Copy($Der, $modulus.Content + $leadingZero, $parameters.Modulus, 0, $parameters.Modulus.Length)
    [Array]::Copy($Der, $exponent.Content, $parameters.Exponent, 0, $parameters.Exponent.Length)
    $parameters
}

# The bytes of the base64 body of a PEM file. What surrounds the body (the armor lines, text
# before and after them) is not the key.
function Read-PemBody([string] $Path) {
    $text = [IO.File]::ReadAllText($Path)
    $body = [regex]::Match($text, '-----BEGIN PUBLIC KEY-----(?<body>.*?)-----END PUBLIC KEY-----', [Text.RegularExpressions.RegexOptions]::Singleline)
    if (-not $body.Success) {
        throw "there is no PUBLIC KEY block in it"
    }
    try {
        [Convert]::FromBase64String(($body.Groups['body'].Value -replace '\s', ''))
    } catch [FormatException] {
        throw "its base64 is not well formed"
    }
}

# An RSA-4096 signature is 512 bytes. A file beyond this bound is not a signature.
$signatureLength = (Get-Item -LiteralPath $Signature).Length
if ($signatureLength -lt 1 -or $signatureLength -gt 1024) {
    Stop-Unsigned "$Signature is $signatureLength bytes, which is not a signature (1 to 1024)"
}

try {
    $parameters = Read-RsaParameters (Read-PemBody $PublicKeyPem)
} catch {
    Stop-Unsigned "the release key $PublicKeyPem cannot be read: $($_.Exception.Message)"
}
try {
    $signatureBytes = [IO.File]::ReadAllBytes($Signature)
} catch {
    Stop-Unsigned "$Signature cannot be read: $($_.Exception.Message)"
}

$valid = $false
$rsa = [System.Security.Cryptography.RSA]::Create()
$sha256 = [System.Security.Cryptography.SHA256]::Create()
try {
    $rsa.ImportParameters($parameters)
    $stream = [IO.File]::OpenRead($File)
    try {
        $hash = $sha256.ComputeHash($stream)
    } finally {
        $stream.Dispose()
    }
    try {
        $valid = $rsa.VerifyHash($hash, $signatureBytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    } catch [System.Security.Cryptography.CryptographicException] {
        $valid = $false # a signature of another length than the key's is not one
    }
} catch {
    Stop-Unsigned "the signature cannot be checked: $($_.Exception.Message)"
} finally {
    $sha256.Dispose()
    $rsa.Dispose()
}

if (-not $valid) {
    Stop-Unsigned "the release signature of $(Split-Path -Leaf $File) is not valid for the key $(Split-Path -Leaf $PublicKeyPem): it is not what the release lane published, or it was changed since. Install nothing from this folder"
}

[Console]::Out.WriteLine("OK: the release signature of $(Split-Path -Leaf $File) is valid (key $(Split-Path -Leaf $PublicKeyPem))")
exit 0
