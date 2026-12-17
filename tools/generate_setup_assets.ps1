param([Parameter(Mandatory)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$buttonShape = [Drawing.Drawing2D.GraphicsPath]::new()
$buttonShape.AddArc(0, 0, 24, 24, 180, 90)
$buttonShape.AddArc(184, 0, 24, 24, 270, 90)
$buttonShape.AddArc(184, 48, 24, 24, 0, 90)
$buttonShape.AddArc(0, 48, 24, 24, 90, 90)
$buttonShape.CloseFigure()
$buttonColors = @{
    'primary.png' = [Drawing.Color]::FromArgb(30, 86, 199)
    'primary-hover.png' = [Drawing.Color]::FromArgb(25, 74, 179)
    'primary-pressed.png' = [Drawing.Color]::FromArgb(21, 63, 153)
}
try {
    foreach ($state in $buttonColors.GetEnumerator()) {
        $bitmap = [Drawing.Bitmap]::new(208, 72)
        $canvas = [Drawing.Graphics]::FromImage($bitmap)
        $brush = [Drawing.SolidBrush]::new($state.Value)
        try {
            $canvas.Clear([Drawing.Color]::White)
            $canvas.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $canvas.FillPath($brush, $buttonShape)
            $bitmap.Save((Join-Path $OutputDirectory $state.Key), [Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $brush.Dispose()
            $canvas.Dispose()
            $bitmap.Dispose()
        }
    }
} finally { $buttonShape.Dispose() }
