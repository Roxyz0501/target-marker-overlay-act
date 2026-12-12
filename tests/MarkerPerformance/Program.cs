using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Forms;
using TargetMarkerOverlay;

// Release build, synthetic input only. No ACT startup, network, config or visible windows.
internal static class Program
{
    private static readonly Func<long> Allocated = (Func<long>)Delegate.CreateDelegate(
        typeof(Func<long>), typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread"));
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    private static void Main(string[] options)
    {
        Console.WriteLine("Plugin " + typeof(OverlayForm).Assembly.GetName().Version);
        var tracker = new MarkerStateTracker();
        int changed = 0;
        tracker.StateChanged += (s, e) => changed++;
        tracker.Activity += (s, e) => { };
        var noise = new[] {
            "21|2026-01-01T11:22:33.456+09:00|10000001|Sample|1234|Action|40001000|Enemy|1|0|2|0|3|0|4|0|5|0|6|0|7|0|8|0|12345|12345|0|0|checksum",
            "38|2026-01-01T11:22:33.456+09:00|10000001|Sample|13|100|55000|55000|10000|10000|0|0|0|0|checksum",
            "26|2026-01-01T11:22:33.456+09:00|123|Status|10.00|10000001|Sample|40001000|Enemy|00|50000|0|checksum",
            "[11:22:33.456] ActionEffect 15:10000001:Sample:1234:Action:40001000:Enemy:1:0:2:0:3:0:4:0:5:0:6:0:7:0:8:0:checksum"
        };
        Measure("unrelated", 200000, i => tracker.ProcessLine(noise[i % noise.Length]));
        for (int i = 0; i < 8; i++)
        {
            tracker.ProcessLine("03|t|1000000" + i + "|Player " + i + "|13|100|extra");
            tracker.ProcessLine("29|t|Add|" + i + "|1|Source|1000000" + i + "|Player " + i + "|hash");
        }
        var repeated = new[] {
            "29|t|Add|0|1|Source|10000000|Player 0|hash",
            "[11:22:33.456] SignMarker 1D:Add:0:1:Source:10000000:Player 0:hash",
            "03|t|10000000|Player 0|13|100|0|extra|extra|extra|extra|extra|hash",
            "[11:22:33.456] AddCombatant 03:10000000:Player 0:13:100:extra:extra:hash"
        };
        Measure("duplicate", 80000, i => tracker.ProcessLine(repeated[i % repeated.Length]));
        changed = 0;
        for (int i = 0; i < 80000; i++) tracker.ProcessLine(repeated[i % repeated.Length]);
        Console.WriteLine("Duplicate StateChanged: " + changed);
        var live = new[] {
            "29|t|Update|0|1|Source|10000010|Another|hash",
            "03|t|10000010|Another|18|100|0|extra|extra|extra|extra|hash",
            "29|t|Delete|0|1|Source|10000010|Another|hash",
            "04|t|10000010|Another|hash",
            "29|t|Add|0|1|Source|10000000|Player 0|hash"
        };
        Measure("changes", 80000, i => tracker.ProcessLine(live[i % live.Length]));
        if (tracker.Snapshot().Count != 8) throw new Exception("Unexpected marker count");
        var settings = new PluginSettings { Language = "ja", OverlayEnabled = false };
        Measure("create/dispose form", 5, i => { using (new OverlayForm(settings, tracker)) { } });
        using (var form = new OverlayForm(settings, tracker))
        using (var bitmap = new Bitmap(360, 460))
        using (var g = Graphics.FromImage(bitmap))
        using (var args = new PaintEventArgs(g, new Rectangle(0, 0, 360, 460)))
        {
            form.ClientSize = bitmap.Size;
            var paint = (Action<PaintEventArgs>)Delegate.CreateDelegate(typeof(Action<PaintEventArgs>), form, typeof(OverlayForm).GetMethod("OnPaint", Private));
            var rows = typeof(OverlayForm).GetField("rows", Private);
            rows.SetValue(form, tracker.Snapshot());
            Measure("8-row paint", 100, i => { g.Clear(form.BackColor); paint(args); });
            foreach (int width in new[] { 360, 240, 108 })
            {
                settings.ShowCharacterName = width != 108;
                settings.AnonymousMode = width == 240;
                form.MinimumSize = Size.Empty;
                form.Width = width;
                g.Clear(form.BackColor); paint(args);
                using (var png = new MemoryStream())
                using (var sha = SHA256.Create())
                {
                    bitmap.Save(png, ImageFormat.Png);
                    if (Array.IndexOf(options, "--images") >= 0)
                        File.WriteAllBytes(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, width + ".png"), png.ToArray());
                    Console.WriteLine(width + "px image " + BitConverter.ToString(sha.ComputeHash(png.ToArray())).Replace("-", ""));
                }
            }
        }
        using (var host = new Panel())
        using (var form = new OverlayForm(settings, tracker) { TopLevel = false })
        {
            host.Controls.Add(form);
            settings.OverlayEnabled = true;
            settings.HideWhenEmpty = false;
            form.ApplySettings(settings);
            Application.DoEvents();
            int invalidations = 0;
            form.Invalidated += (s, e) => invalidations++;
            Task.Run(() =>
            {
                for (int i = 0; i < 500; i++)
                {
                    tracker.ProcessLine("29|t|Delete|0|1|Source|10000000|Player 0|hash");
                    tracker.ProcessLine(repeated[0]);
                }
                tracker.ProcessLine("29|t|Delete|0|1|Source|10000000|Player 0|hash");
            }).GetAwaiter().GetResult();
            Application.DoEvents();
            Console.WriteLine("Burst x 1001: " + invalidations + " invalidations");
        }
    }

    private static void Measure(string label, int count, Action<int> run)
    {
        using (var process = Process.GetCurrentProcess())
        {
            for (int i = 0; i < Math.Min(1000, count / 10); i++) run(i);
            var samples = new double[5];
            var cpu = new double[5];
            var allocations = new long[5];
            var timer = new Stopwatch();
            for (int k = 0; k < samples.Length; k++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var start = process.TotalProcessorTime;
                var bytes = Allocated();
                timer.Restart();
                for (int i = 0; i < count; i++) run(i);
                timer.Stop();
                allocations[k] = Allocated() - bytes;
                cpu[k] = (process.TotalProcessorTime - start).TotalMilliseconds;
                samples[k] = timer.Elapsed.TotalMilliseconds;
            }
            Array.Sort(samples); Array.Sort(cpu); Array.Sort(allocations);
            Console.WriteLine("{0} x {1}: median wall {2:F2} ms, process CPU {3:F2} ms, managed thread {4} B", label, count, samples[2], cpu[2], allocations[2]);
        }
    }
}
