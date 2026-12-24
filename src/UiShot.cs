using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LocalLens;

// Visual verification helper (LocalLens.exe --uishot <folder>): renders the real
// settings surface, its animated dropdown, the quick translation dialog and the
// image translation window against a local mock OpenCode Go endpoint.
internal static class UiShot
{
    public static int Run(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            QuickSettings.Current.ApiKey = "sk-ui-shot";
            QuickSettings.Current.Enabled = false;
            using (var panelOff = new ControlPanel(true, false, true, () => { }, _ => { }, () => { }, "auto", "ru", null))
            {
                panelOff.StartPosition = FormStartPosition.Manual;
                var work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
                panelOff.Location = new Point(work.Left + Math.Max(20, (work.Width - panelOff.Width) / 2), work.Top + 30);
                panelOff.Show();
                panelOff.TopMost = true;
                panelOff.Activate();
                panelOff.BringToFront();
                Pump(160);
                SaveScreen(panelOff.Bounds, Path.Combine(dir, "panel-off.png"));
                panelOff.Dispose();
            }
            QuickSettings.Current.Enabled = true;
            using var mock = new MockOpenCode();
            OpenCodeClient.EndpointOverride = $"http://127.0.0.1:{mock.Port}/v1/chat/completions";

            using (var panel = new ControlPanel(true, false, true, () => { }, _ => { }, () => { }, "auto", "ru", null))
            {
                panel.StartPosition = FormStartPosition.Manual;
                var work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
                panel.Location = new Point(work.Left + Math.Max(20, (work.Width - panel.Width) / 2), work.Top + 20);
                panel.Show();
                panel.TopMost = true;
                panel.Activate();
                panel.BringToFront();
                Pump(180);
                SaveScreen(panel.Bounds, Path.Combine(dir, "panel.png"));
                panel.TopMost = false;
                panel.Activate();
                Pump(120);
                if (panel.OpenSourceListForTest())
                {
                    Pump(90);
                    SaveCapture(panel, 360, Path.Combine(dir, "list-opening.png"));
                    Pump(260);
                    SaveCapture(panel, 360, Path.Combine(dir, "list-open.png"));
                    panel.CloseOpenListForTest();
                    Pump(75);
                    SaveCapture(panel, 360, Path.Combine(dir, "list-closing.png"));
                    Pump(200);
                }
                // Toggling neuro mode at runtime must show/hide the key block and
                // relayout without throwing on the UI thread.
                panel.ToggleNeuroForTest();
                Pump(60);
                panel.ToggleNeuroForTest();
                Pump(60);
                panel.Dispose();
            }

            using (var indicator = new StatusIndicator())
            {
                void Shot(IndicatorState state, string name)
                {
                    indicator.SetState(state);
                    Pump(90);
                    using var bmp = new Bitmap(indicator.Width, indicator.Height);
                    indicator.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    bmp.Save(Path.Combine(dir, name));
                }
                Shot(IndicatorState.Active, "indicator-active.png");
                Shot(IndicatorState.Translating, "indicator-busy.png");
                Shot(IndicatorState.Error, "indicator-error.png");
                indicator.SetState(IndicatorState.Hidden);
                indicator.Dispose();
            }

            using (var logo = new QuickLogoForm())
            {
                var work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
                logo.Location = new Point(work.Left + 60, work.Top + 60);
                logo.Show();
                logo.TopMost = true;
                logo.BringToFront();
                Layer.SetWindowPosPublic(logo.Handle, new IntPtr(-1), 60, 60, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
                Pump(80);
                string regText;
                try { using var rg = logo.CreateGraphics(); regText = logo.Region == null ? "null" : logo.Region.GetBounds(rg).ToString(); }
                catch { regText = "err"; }
                File.WriteAllText(Path.Combine(dir, "logo-state.txt"),
                    $"visible={logo.Visible} bounds={logo.Bounds} handle={logo.Handle} winvisible={Layer.IsWindowVisible(logo.Handle)} topmost={logo.TopMost} region={regText} op={logo.Opacity}");
                using (var fb = new Bitmap(300, 300))
                {
                    using (var fg = Graphics.FromImage(fb)) fg.CopyFromScreen(0, 0, 0, 0, new Size(300, 300));
                    fb.Save(Path.Combine(dir, "logo-screen.png"));
                }
                SaveScreen(Rectangle.Inflate(logo.Bounds, 8, 8), Path.Combine(dir, "logo.png"));
                logo.Hide();
                logo.Dispose();
            }

            using (var quick = new QuickTranslateForm(
                       "LocalLens highlights English labels, keeps the layout intact and shows the Russian translation as soon as it is ready.",
                       "ru", "deepseek-v4.1-flash"))
            {
                quick.Show();
                quick.TopMost = true;
                quick.Activate();
                queryUntil(() => quick.Text.Contains("быстрый перевод"));
                Pump(650);
                SaveScreen(quick.Bounds, Path.Combine(dir, "quick.png"));
                quick.Dispose();
            }

            using (var source = MakeSampleImage())
            using (var image = new ImageTranslateForm(source, "ru", "hy4"))
            {
                image.Show();
                image.TopMost = true;
                image.Activate();
                Pump(1200);
                SaveScreen(image.Bounds, Path.Combine(dir, "image.png"));
                image.Dispose();
            }
            OpenCodeClient.EndpointOverride = null;
            return 0;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(Path.Combine(dir, "error.txt"), ex.ToString()); } catch { }
            return 1;
        }
    }

    static void queryUntil(Func<bool> condition)
    {
        var until = Environment.TickCount64 + 1500;
        while (!condition() && Environment.TickCount64 < until) { Application.DoEvents(); Thread.Sleep(10); }
    }

    static Bitmap MakeSampleImage()
    {
        var bmp = new Bitmap(680, 380, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(18, 24, 34));
        using var titleFont = new Font("Segoe UI", 28f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var itemFont = new Font("Segoe UI", 21f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var smallFont = new Font("Segoe UI", 13f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var white = new SolidBrush(Color.FromArgb(244, 247, 252));
        using var muted = new SolidBrush(Color.FromArgb(150, 168, 192));
        using var blue = new SolidBrush(Color.FromArgb(49, 102, 199));
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.DrawString("Game Settings", titleFont, white, 34, 24);
        g.DrawString("Configure audio, controls and language", smallFont, muted, 36, 62);
        g.FillRectangle(blue, 34, 104, 330, 58);
        g.DrawString("Audio Settings", itemFont, white, 60, 121);
        g.DrawString("Video Settings", itemFont, white, 60, 192);
        g.DrawString("Control Bindings", itemFont, white, 60, 254);
        g.DrawString("Apply", itemFont, white, 60, 316);
        g.DrawString("Back", itemFont, muted, 540, 316);
        return bmp;
    }

    static void Pump(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    static void SaveCapture(Control anchor, int extraHeight, string path)
    {
        var rect = anchor.Bounds;
        rect.Inflate(12, 12);
        rect.Height += extraHeight;
        rect.Intersect(Screen.PrimaryScreen?.Bounds ?? rect);
        SaveScreen(rect, path);
    }

    static void SaveScreen(Rectangle rect, string path)
    {
        using var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(rect.Location, Point.Empty, rect.Size, CopyPixelOperation.SourceCopy);
        bmp.Save(path, ImageFormat.Png);
    }

    sealed class MockOpenCode : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _cts = new();
        public int Port { get; }

        public MockOpenCode()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(Loop);
        }

        async Task Loop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => Serve(client));
            }
        }

        static async Task Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var ms = new MemoryStream();
                    var buffer = new byte[4096];
                    int headerEnd = -1, contentLength = 0;
                    while (true)
                    {
                        int n = await stream.ReadAsync(buffer);
                        if (n <= 0) break;
                        ms.Write(buffer, 0, n);
                        byte[] data = ms.ToArray();
                        if (headerEnd < 0)
                        {
                            string ascii = Encoding.ASCII.GetString(data);
                            int sep = ascii.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                            if (sep >= 0)
                            {
                                headerEnd = sep;
                                foreach (string line in ascii[..sep].Split("\r\n"))
                                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                        int.TryParse(line[15..].Trim(), out int len)) contentLength = len;
                            }
                        }
                        if (headerEnd >= 0 && data.Length >= headerEnd + 4 + contentLength) break;
                    }
                    byte[] all = ms.ToArray();
                    string body = headerEnd >= 0 && headerEnd + 4 <= all.Length
                        ? Encoding.UTF8.GetString(all, headerEnd + 4, all.Length - headerEnd - 4) : "";
                    string content;
                    if (body.Contains("\"image_url\"", StringComparison.Ordinal))
                    {
                        content = "{\"blocks\":[" +
                                  "{\"text\":\"Game Settings\",\"translation\":\"Настройки игры\",\"box\":[50,50,400,80]}," +
                                  "{\"text\":\"Audio Settings\",\"translation\":\"Настройки звука\",\"box\":[50,270,480,130]}," +
                                  "{\"text\":\"Video Settings\",\"translation\":\"Настройки видео\",\"box\":[85,490,360,70]}," +
                                  "{\"text\":\"Control Bindings\",\"translation\":\"Назначение кнопок\",\"box\":[85,660,400,70]}," +
                                  "{\"text\":\"Apply\",\"translation\":\"Применить\",\"box\":[85,820,180,70]}," +
                                  "{\"text\":\"Back\",\"translation\":\"Назад\",\"box\":[790,820,140,70]}]}";
                    }
                    else
                    {
                        content = "LocalLens подсвечивает английские надписи, сохраняет вёрстку и показывает русский перевод, как только он готов.";
                    }
                    string response = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { message = new { content } } }
                    });
                    byte[] payload = Encoding.UTF8.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " +
                        Encoding.UTF8.GetByteCount(response) + "\r\nConnection: close\r\n\r\n" + response);
                    await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                }
                catch { }
            }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }
}
