# Windows PowerShell 5.1 WinRT bridge. Only a fixed exit code leaves this process.
param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference='Stop'
function Wait-LocalOcr($operation,[type]$type) {
    $method=[System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and
        $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    } | Select-Object -First 1
    $task=$method.MakeGenericMethod($type).Invoke($null,@($operation))
    return $task.GetAwaiter().GetResult()
}
try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $fileType=[Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
    $streamType=[Windows.Storage.Streams.IRandomAccessStreamWithContentType,Windows.Storage.Streams,ContentType=WindowsRuntime]
    $decoderType=[Windows.Graphics.Imaging.BitmapDecoder,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
    $bitmapType=[Windows.Graphics.Imaging.SoftwareBitmap,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
    $engineType=[Windows.Media.Ocr.OcrEngine,Windows.Foundation,ContentType=WindowsRuntime]
    $resultType=[Windows.Media.Ocr.OcrResult,Windows.Foundation,ContentType=WindowsRuntime]
    $lang=$engineType::AvailableRecognizerLanguages | Where-Object LanguageTag -like 'zh-Hans*' | Select-Object -First 1
    if(!$lang){exit 2}
    $engine=$engineType::TryCreateFromLanguage($lang)
    $file=Wait-LocalOcr ($fileType::GetFileFromPathAsync([IO.Path]::GetFullPath($Path))) $fileType
    $stream=Wait-LocalOcr ($file.OpenReadAsync()) $streamType
    $decoder=Wait-LocalOcr ($decoderType::CreateAsync($stream)) $decoderType
    $bitmap=Wait-LocalOcr ($decoder.GetSoftwareBitmapAsync()) $bitmapType
    $result=Wait-LocalOcr ($engine.RecognizeAsync($bitmap)) $resultType
    $previous=''
    $bottom=0;$center=0;$count=0
    foreach($line in $result.Lines){
        $words=@($line.Words | ForEach-Object {$_})
        if(!$words.Length){continue}
        $box=$words[0].BoundingRect
        $last=$words[-1].BoundingRect
        $x=($box.X+$last.X+$last.Width)/2
        $y=$box.Y+$box.Height/2
        if($x -lt .18*$bitmap.PixelWidth -or $x -gt .82*$bitmap.PixelWidth -or
           $y -lt .15*$bitmap.PixelHeight -or $y -gt .85*$bitmap.PixelHeight){$previous='';continue}
        $plain=$line.Text -replace '\s',''
        $pattern='^账号登录过期[，,、]?请重新登录(?:或保存账号密码)?[。！!]?$'
        if($plain -cmatch $pattern){exit 7}
        $adjacent=$previous -and $count -lt 3 -and $box.Y -ge $bottom-5 -and
            $box.Y-$bottom -le 2*$box.Height -and [Math]::Abs($center-$x) -le .15*$bitmap.PixelWidth
        if($plain.StartsWith('账号')){$previous=$plain;$count=1}
        elseif($adjacent){
            $previous+=$plain;$count++
            if($previous -cmatch $pattern){exit 7}
        }else{$previous='';$count=0}
        $center=$x
        $bottom=$box.Y+$box.Height
    }
    exit 0
} catch {exit 2}
