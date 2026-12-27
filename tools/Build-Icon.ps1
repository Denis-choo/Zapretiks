# Rebuild the multi-resolution Windows icon from the title-bar drawing (Windows PowerShell -STA).
param([string] $Preview)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
$app = Join-Path (Split-Path $PSScriptRoot) 'Zapretiks.App'
$brand = [Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText((Join-Path $app 'Resources/Brand.xaml')))
function Render-IconFrame($Source, [int]$Size) {
    $visual = [Windows.Media.DrawingVisual]::new()
    [Windows.Media.RenderOptions]::SetBitmapScalingMode($visual, 'HighQuality')
    $context = $visual.RenderOpen()
    $context.DrawImage($Source, [Windows.Rect]::new(0,0,$Size,$Size))
    $context.Close()
    $target = [Windows.Media.Imaging.RenderTargetBitmap]::new($Size,$Size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $target.Render($visual)
    return $target
}
$sizes = 16,20,24,28,32,36,40,48,56,64,96,128,256
$source = Render-IconFrame $brand['ZapretiksMark'] 1024
$stream = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($stream)
$writer.Write([uint16]0)
$writer.Write([uint16]1)
$writer.Write([uint16]$sizes.Count)
$frames = [IO.MemoryStream]::new()
foreach ($size in $sizes) {
    $png = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create((Render-IconFrame $source $size)))
    $frame = [IO.MemoryStream]::new()
    $png.Save($frame)
    if ($Preview) { [IO.File]::WriteAllBytes((Join-Path $Preview "mark-$size.png"),$frame.ToArray()) }
    # ICONDIRENTRY represents a 256-pixel edge as zero.
    $writer.Write([byte]($size % 256))
    $writer.Write([byte]($size % 256))
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([uint32]$frame.Length)
    $writer.Write([uint32](6 + 16 * $sizes.Count + $frames.Length))
    $frame.WriteTo($frames)
    $frame.Dispose()
}
$frames.WriteTo($stream)
[IO.File]::WriteAllBytes((Join-Path $app 'Assets/Zapretiks.ico'),$stream.ToArray())
$writer.Dispose()
$frames.Dispose()
