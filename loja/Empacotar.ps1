# Gera o pacote para a Microsoft Store em loja\saida. Os valores vêm de identidade.txt.
# A pasta loja\saida\conteudo pode ser registrada para testes: Add-AppxPackage -Register loja\saida\conteudo\AppxManifest.xml
$ErrorActionPreference = 'Stop'
$raiz = Split-Path $PSScriptRoot
$saida = Join-Path $PSScriptRoot 'saida'
$conteudo = Join-Path $saida 'conteudo'
$ferramentas = Join-Path $PSScriptRoot 'ferramentas'
if (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") { $env:Path = "$env:USERPROFILE\.dotnet;$env:Path" }

$id = @{}
foreach ($linha in Get-Content "$PSScriptRoot\identidade.txt" -Encoding UTF8) {
    if ($linha -match '^\s*([^#=]+)=(.+)$') { $id[$Matches[1].Trim()] = $Matches[2].Trim() }
}

function Invoke-Tool($exe, $argumentos) {
    $texto = & $exe @argumentos
    if ($LASTEXITCODE -ne 0) { throw "Falha em $(Split-Path $exe -Leaf):`n$($texto -join "`n")" }
}

# Ferramentas de empacotamento da Microsoft, baixadas do NuGet na primeira vez.
if (-not (Test-Path "$ferramentas\makeappx.exe")) {
    $versao = '10.0.28000.3231'
    $zip = Join-Path $env:TEMP "sdk-$([guid]::NewGuid().ToString('N')).zip"
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/microsoft.windows.sdk.buildtools/$versao/microsoft.windows.sdk.buildtools.$versao.nupkg" -OutFile $zip -UseBasicParsing
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    New-Item -ItemType Directory -Force $ferramentas | Out-Null
    $arquivo = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($e in $arquivo.Entries | Where-Object { $_.FullName -match '^bin/[^/]+/x64/[^/]+$' }) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($e, "$ferramentas\$($e.Name)", $true)
        }
    } finally { $arquivo.Dispose() }
    Remove-Item $zip
}
foreach ($exe in 'makeappx.exe', 'makepri.exe') {
    $assinatura = Get-AuthenticodeSignature "$ferramentas\$exe"
    if ($assinatura.Status -ne 'Valid' -or $assinatura.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') { throw "$exe não está assinado pela Microsoft." }
}

if (Test-Path $conteudo) { Remove-Item $conteudo -Recurse -Force }
New-Item -ItemType Directory -Force "$conteudo\Assets" | Out-Null
Invoke-Tool 'dotnet' @('publish', "$raiz\src\Instante", '-c', 'Release', '-o', $conteudo, '--nologo', '-v', 'q', "-p:Version=$($id.versao)")
# O programa publicado não pode revelar pastas deste computador.
$bytes = [IO.File]::ReadAllBytes("$conteudo\Historicopia.exe")
foreach ($texto in [Text.Encoding]::GetEncoding(28591).GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1)) {
    foreach ($proibido in $raiz, $env:USERPROFILE, 'RSDS', 'MPDB', '.pdb') { if ($texto.Contains($proibido)) { throw "O programa contém um caminho ou dados de depuração: $proibido" } }
}
# A inicialização do Windows não aceita argumentos: com este nome, o programa já abre como monitor.
Copy-Item "$conteudo\Historicopia.exe" "$conteudo\HistoricopiaMonitor.exe"
Copy-Item "$conteudo\Historicopia.exe.config" "$conteudo\HistoricopiaMonitor.exe.config"

# Ícones: o mesmo relógio de app.ico, desenhado em cada tamanho.
Add-Type -AssemblyName System.Drawing
function New-Icon([string]$nome, [int]$largura, [int]$altura, [double]$parte) {
    $bmp = New-Object Drawing.Bitmap $largura, $altura
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $d = [Math]::Min($largura, $altura) * $parte
    $x = ($largura - $d) / 2; $y = ($altura - $d) / 2
    $fundo = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0, 103, 192))
    $g.FillEllipse($fundo, [single]$x, [single]$y, [single]$d, [single]$d)
    $caneta = New-Object Drawing.Pen ([Drawing.Color]::White), ([single]($d * 0.092))
    $caneta.StartCap = $caneta.EndCap = 'Round'; $caneta.LineJoin = 'Round'
    $pontos = @(@(0.5, 0.225), @(0.5, 0.535), @(0.705, 0.66)) | ForEach-Object { New-Object Drawing.PointF ([single]($x + $d * $_[0])), ([single]($y + $d * $_[1])) }
    $g.DrawLines($caneta, [Drawing.PointF[]]$pontos)
    $bmp.Save($nome, [Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose(); $fundo.Dispose(); $caneta.Dispose()
}
foreach ($escala in 100, 125, 150, 200, 400) {
    $f = $escala / 100
    $quadro = { param($n) [int][Math]::Round($n * $f, [MidpointRounding]::AwayFromZero) }
    New-Icon "$conteudo\Assets\Square44x44Logo.scale-$escala.png" (& $quadro 44) (& $quadro 44) 0.94
    New-Icon "$conteudo\Assets\Square150x150Logo.scale-$escala.png" (& $quadro 150) (& $quadro 150) 0.5
    New-Icon "$conteudo\Assets\Wide310x150Logo.scale-$escala.png" (& $quadro 310) (& $quadro 150) 0.5
    New-Icon "$conteudo\Assets\StoreLogo.scale-$escala.png" (& $quadro 50) (& $quadro 50) 0.94
}
foreach ($t in 16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256) {
    New-Icon "$conteudo\Assets\Square44x44Logo.targetsize-$t.png" $t $t 0.94
    foreach ($forma in 'unplated', 'lightunplated') { Copy-Item "$conteudo\Assets\Square44x44Logo.targetsize-$t.png" "$conteudo\Assets\Square44x44Logo.targetsize-${t}_altform-$forma.png" }
}
New-Icon "$saida\icone-loja-300.png" 300 300 0.94

$xml = New-Object Xml.XmlDocument
$xml.PreserveWhitespace = $true
$xml.Load("$PSScriptRoot\AppxManifest.xml")
$xml.Package.Identity.Name = $id.nome
$xml.Package.Identity.Publisher = $id.editor
$xml.Package.Identity.Version = "$($id.versao).0"   # a quarta parte é reservada à Store
$xml.Package.Properties.PublisherDisplayName = $id.exibido
$xml.Save("$conteudo\AppxManifest.xml")

# Textos do pacote em cada idioma; só entram no resources.pri.
$textos = @{ 'en-US' = 'Continuous history of your files'; 'pt-BR' = 'Histórico contínuo dos seus arquivos' }
foreach ($idioma in $textos.Keys) {
    New-Item -ItemType Directory -Force "$conteudo\Strings\$idioma" | Out-Null
    $resw = '<?xml version="1.0" encoding="utf-8"?><root><resheader name="resmimetype"><value>text/microsoft-resx</value></resheader><resheader name="version"><value>2.0</value></resheader>' +
        '<resheader name="reader"><value>System.Resources.ResXResourceReader</value></resheader><resheader name="writer"><value>System.Resources.ResXResourceWriter</value></resheader>' +
        "<data name=`"Description`" xml:space=`"preserve`"><value>$($textos[$idioma])</value></data></root>"
    [IO.File]::WriteAllText("$conteudo\Strings\$idioma\Resources.resw", $resw)
}

$pri = Join-Path $saida 'priconfig.xml'
Invoke-Tool "$ferramentas\makepri.exe" @('createconfig', '/cf', $pri, '/dq', 'lang-en-US_scale-200', '/pv', '10.0.0', '/o')
# Um pacote único: sem isto, os ícones de outras escalas iriam para arquivos separados.
$cfg = New-Object Xml.XmlDocument; $cfg.Load($pri)
foreach ($n in @($cfg.SelectNodes('//packaging'))) { [void]$n.ParentNode.RemoveChild($n) }
$cfg.Save($pri)
Invoke-Tool "$ferramentas\makepri.exe" @('new', '/pr', $conteudo, '/cf', $pri, '/mn', "$conteudo\AppxManifest.xml", '/of', "$conteudo\resources.pri", '/o')
Remove-Item "$conteudo\Strings" -Recurse
$pacote = Join-Path $saida "Historicopia_$($id.versao).0.msix"
Invoke-Tool "$ferramentas\makeappx.exe" @('pack', '/d', $conteudo, '/p', $pacote, '/o')
if ($id.editor -eq 'CN=Teste') { Write-Warning 'Identidade de teste: preencha identidade.txt antes de enviar à Store.' }
Get-Item $pacote | Select-Object Name, Length