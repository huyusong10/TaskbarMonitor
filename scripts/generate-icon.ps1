<#
.SYNOPSIS
    使用 WPF 矢量渲染引擎从 Logo A 棱镜芯片几何生成多尺寸高清 PNG-in-ICO (assets\app.ico)。
    与 assets\logo.svg 保持同一套 64x64 坐标系与配色，确保 16px 托盘到 256px EXE 图标同样清晰锐利。
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$outIco = Join-Path $repoRoot "assets\app.ico"
$outPreview = Join-Path $env:TEMP "taskbarmonitor-logo-preview.png"

Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName WindowsBase

$csharp = @"
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static class IconGenerator
{
    private static Color Hex(string h, byte a = 255)
    {
        string s = h.TrimStart('#');
        byte r = Convert.ToByte(s.Substring(0, 2), 16);
        byte g = Convert.ToByte(s.Substring(2, 2), 16);
        byte b = Convert.ToByte(s.Substring(4, 2), 16);
        return Color.FromArgb(a, r, g, b);
    }

    public static byte[] RenderPng(int size)
    {
        double s = size / 64.0;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(s, s));

            // 1. 圆角方盾渐变底
            var bgBrush = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(6, 4),
                EndPoint = new Point(58, 60)
            };
            bgBrush.GradientStops.Add(new GradientStop(Hex("#2B8CFF"), 0.0));
            bgBrush.GradientStops.Add(new GradientStop(Hex("#1463E8"), 0.55));
            bgBrush.GradientStops.Add(new GradientStop(Hex("#0B3B99"), 1.0));
            dc.DrawRoundedRectangle(bgBrush, null, new Rect(4, 4, 56, 56), 14, 14);

            // 2. 顶部微光斜切面（裁剪在圆角方盾内）
            var clipGeo = new RectangleGeometry(new Rect(4, 4, 56, 56), 14, 14);
            dc.PushClip(clipGeo);
            var sheenBrush = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(8, 6),
                EndPoint = new Point(40, 38)
            };
            sheenBrush.GradientStops.Add(new GradientStop(Color.FromArgb(82, 255, 255, 255), 0.0));
            sheenBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));
            var sheenGeo = Geometry.Parse("M4,4 H60 V28 C45,22 25,26 4,36 Z");
            dc.DrawGeometry(sheenBrush, null, sheenGeo);
            dc.Pop();

            // 3. 外框柔和亮描边
            var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(56, 255, 255, 255)), 1.5);
            dc.DrawRoundedRectangle(null, borderPen, new Rect(4.75, 4.75, 54.5, 54.5), 13.25, 13.25);

            // 4. 小尺寸 (<=20px) 略微精简或加粗保证 16px 托盘清晰不糊
            double pinWidth = size <= 20 ? 3.2 : 2.7;
            var pinPen = new Pen(new SolidColorBrush(Hex("#B8DCFF")), pinWidth)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            double[] pos = size <= 20 ? new[] { 25.0, 39.0 } : new[] { 23.0, 32.0, 41.0 };
            foreach (double p in pos)
            {
                dc.DrawLine(pinPen, new Point(p, 11.5), new Point(p, 16));
                dc.DrawLine(pinPen, new Point(p, 48), new Point(p, 52.5));
                dc.DrawLine(pinPen, new Point(11.5, p), new Point(16, p));
                dc.DrawLine(pinPen, new Point(48, p), new Point(52.5, p));
            }

            // 5. 芯片内核框
            var coreFill = new SolidColorBrush(Color.FromArgb(122, 11, 36, 92));
            var corePen = new Pen(Brushes.White, size <= 20 ? 3.2 : 2.6);
            dc.DrawRoundedRectangle(coreFill, corePen, new Rect(17, 17, 30, 30), 7, 7);

            // 6. 翡翠绿脉搏折线
            var pulsePen = new Pen(new SolidColorBrush(Hex("#5BF0B5")), size <= 20 ? 4.0 : 3.0)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            var pulseGeo = new StreamGeometry();
            using (var ctx = pulseGeo.Open())
            {
                ctx.BeginFigure(new Point(21.5, 33), false, false);
                ctx.PolyLineTo(new[]
                {
                    new Point(26.5, 33),
                    new Point(29.5, 25),
                    new Point(34.0, 39),
                    new Point(37.5, 30.5),
                    new Point(42.5, 30.5)
                }, true, true);
            }
            pulseGeo.Freeze();
            dc.DrawGeometry(null, pulsePen, pulseGeo);

            // 7. 右上角实时绿灯
            var dotFill = new SolidColorBrush(Hex("#2EE59D"));
            var dotPen = new Pen(new SolidColorBrush(Hex("#0E44AD")), 2.0);
            dc.DrawEllipse(dotFill, dotPen, new Point(49, 15), 4.6, 4.6);

            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public static void BuildIco(string icoPath, int[] sizes)
    {
        var frames = new byte[sizes.Length][];
        for (int i = 0; i < sizes.Length; i++)
        {
            frames[i] = RenderPng(sizes[i]);
        }

        using var fs = new FileStream(icoPath, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);

        // ICONDIR header (6 bytes)
        bw.Write((ushort)0);
        bw.Write((ushort)1); // type = ICO
        bw.Write((ushort)sizes.Length);

        int offset = 6 + sizes.Length * 16;
        for (int i = 0; i < sizes.Length; i++)
        {
            int sz = sizes[i];
            byte[] data = frames[i];
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)0);  // palette
            bw.Write((byte)0);  // reserved
            bw.Write((ushort)1); // color planes
            bw.Write((ushort)32); // bpp
            bw.Write((uint)data.Length);
            bw.Write((uint)offset);
            offset += data.Length;
        }

        for (int i = 0; i < frames.Length; i++)
        {
            bw.Write(frames[i]);
        }
    }
}
"@

Add-Type -TypeDefinition $csharp -ReferencedAssemblies @(
    [System.Windows.Media.DrawingVisual].Assembly.Location,
    [System.Windows.FrameworkElement].Assembly.Location,
    [System.Windows.Point].Assembly.Location,
    [System.Xaml.XamlReader].Assembly.Location
)

$sizes = @(16, 20, 24, 32, 48, 64, 128, 256)
[IconGenerator]::BuildIco($outIco, $sizes)
[System.IO.File]::WriteAllBytes($outPreview, [IconGenerator]::RenderPng(256))
Write-Host "Generated ICO: $outIco ($((Get-Item $outIco).Length) bytes)"
