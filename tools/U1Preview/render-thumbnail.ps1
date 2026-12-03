Add-Type -AssemblyName System.Drawing
$bitmap = [Drawing.Bitmap]::new(480, 360)
$g = [Drawing.Graphics]::FromImage($bitmap)
$g.Clear([Drawing.Color]::Transparent)
$g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
function Points([single[]]$xy) {
    for ($i = 0; $i -lt $xy.Length; $i += 2) { [Drawing.PointF]::new($xy[$i], $xy[$i + 1]) }
}
function Paint([string]$color, [single[]]$xy) {
    $brush = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($color))
    try { $g.FillPolygon($brush, [Drawing.PointF[]](Points $xy)) } finally { $brush.Dispose() }
}
function Line([string]$color, [single]$weight, [single[]]$xy) {
    $pen = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml($color), $weight)
    $pen.LineJoin = [Drawing.Drawing2D.LineJoin]::Round
    try { $g.DrawLines($pen, [Drawing.PointF[]](Points $xy)) } finally { $pen.Dispose() }
}
function Oval([string]$color, $x, $y, $w, $h) {
    $brush = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($color))
    try { $g.FillEllipse($brush, $x, $y, $w, $h) } finally { $brush.Dispose() }
}
try {
    Oval '#101c26' 45 217 370 95
    Paint '#253f4c' @(55, 239, 265, 322, 422, 260, 210, 178)
    Paint '#142733' @(55, 239, 265, 322, 265, 330, 55, 247)
    Paint '#1b3341' @(265, 322, 422, 260, 422, 268, 265, 330)
    for ($i = 0; $i -lt 9; $i++) {
        $x = 71 + $i * 21
        $y = 235 + $i * 8.3
        Line '#2f4d5a' 1 @($x, $y, ($x + 144), ($y - 57))
    }
    for ($i = 0; $i -lt 7; $i++) {
        $x = 70 + $i * 20
        $y = 233 - $i * 7.8
        Line '#2f4d5a' 1 @($x, $y, ($x + 200), ($y + 79))
    }
    Paint '#375360' @(100, 224, 255, 285, 375, 239, 219, 178)
    Paint '#2c9089' @(105, 141, 252, 199, 252, 276, 105, 218)
    Paint '#1a6569' @(252, 199, 363, 154, 363, 230, 252, 276)
    for ($i = 1; $i -lt 14; $i++) {
        $y = $i * 5.25
        Line '#348e86' 1 @(105, (141 + $y), 252, (199 + $y))
        Line '#287577' 1 @(252, (199 + $y), 363, (154 + $y))
    }
    Paint '#417379' @(150, 203, 202, 223, 202, 246, 150, 225)
    Paint '#102935' @(153, 207, 199, 225, 199, 242, 153, 224)
    Paint '#dc8c59' @(162, 222, 195, 234, 195, 238, 162, 227)
    for ($i = 0; $i -lt 5; $i++) {
        $x = $i * 15
        $y = $i * 6
        Paint '#104050' @((272 + $x), (211 - $y), (279 + $x), (208 - $y), (279 + $x), (232 - $y), (272 + $x), (235 - $y))
        Line '#4c9490' 1 @((272 + $x), (211 - $y), (272 + $x), (235 - $y))
    }
    Paint '#78d9c6' @(96, 128, 251, 190, 369, 143, 213, 82)
    Paint '#56bdae' @(96, 128, 251, 190, 251, 203, 96, 142)
    Paint '#3e9b97' @(251, 190, 369, 143, 369, 157, 251, 203)
    Line '#a4f0db' 2 @(96, 128, 251, 190, 369, 143)
    Paint '#478d86' @(137, 128, 250, 173, 329, 142, 215, 97)
    Paint '#62b5a7' @(137, 128, 250, 173, 250, 177, 137, 133)
    Paint '#2d716c' @(250, 173, 329, 142, 329, 146, 250, 177)
    Paint '#b57855' @(176, 127, 245, 154, 285, 138, 216, 112)
    Paint '#dc9667' @(176, 123, 245, 150, 285, 134, 216, 107)
    Paint '#aa7151' @(245, 150, 285, 134, 285, 138, 245, 154)
    Paint '#c1845e' @(176, 123, 245, 150, 245, 154, 176, 127)
    Line '#f6c093' 1.5 @(176, 123, 245, 150, 285, 134)
    foreach ($screw in (@(@(123, 126), @(209, 94), @(253, 178), @(342, 142)))) {
        Oval '#498e87' $screw[0] $screw[1] 12 7
        Oval '#b7c8c0' ($screw[0] + 1) ($screw[1] + 1) 9 4.5
        Line '#5c716e' 1 @((($screw[0]) + 3), (($screw[1]) + 3), (($screw[0]) + 8), (($screw[1]) + 3.8))
    }
    $bitmap.Save((Join-Path $PSScriptRoot 'fixture-enclosure.png'), [Drawing.Imaging.ImageFormat]::Png)
} finally {
    $g.Dispose()
    $bitmap.Dispose()
}
