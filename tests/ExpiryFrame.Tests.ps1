# Local, synthetic labels only. Never capture the desktop.
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
$dir=[IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('ac4-ocr-'+[guid]::NewGuid().ToString('N')))).FullName
foreach($text in '账号登录过期，请重新登录','请登录账号','网络异常，请重新登录'){
    $file=Join-Path $dir "$([guid]::NewGuid().ToString('N')).png"
    $img=[Drawing.Bitmap]::new(1100,220)
    $graphics=[Drawing.Graphics]::FromImage($img)
    $font=[Drawing.Font]::new('Microsoft YaHei',32)
    try {
        $graphics.Clear([Drawing.Color]::White)
        $graphics.DrawString($text,$font,[Drawing.Brushes]::Black,60,75)
        $img.Save($file,[Drawing.Imaging.ImageFormat]::Png)
    } finally {$font.Dispose();$graphics.Dispose();$img.Dispose()}
    & "$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "$PSScriptRoot/../StarRail/lib/Read-ExpiryFrame.ps1" -Path $file
    $expected=if($text.StartsWith('账号登录过期')){7}else{0}
    if($LASTEXITCODE -ne $expected){throw "OCR exit=$LASTEXITCODE expected=$expected"}
    "PASS local synthetic OCR $text"
}
