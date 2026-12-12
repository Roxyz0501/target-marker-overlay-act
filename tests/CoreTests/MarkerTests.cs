using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using TargetMarkerOverlay;

internal static partial class Program
{
    private const string AddA = "29|t|Add|0|1|Source|1000000A|Alice|hash";
    private const string DeleteA = "29|t|Delete|0|1|Source|1000000A|Alice|hash";
    private const string BindB = "29|t|Add|5|1|Source|1000000B|Bob|hash";

    private static void RunMarkerTests()
    {
        var tracker = new MarkerStateTracker();
        int changes = 0;
        tracker.StateChanged += (s, e) => changes++;
        tracker.ProcessLine("  " + AddA);
        tracker.ProcessLine("[11:22:33] SignMarker 1D:Add:0:1:Source:1000000A:Alice:hash");
        Assert(changes == 1 && tracker.Snapshot().Single().JobId == 0, "raw + parsed add is one change");
        var original = tracker.Snapshot().Single();
        tracker.ProcessLine("03|t|1000000A|Alice|18|100|extra");
        tracker.ProcessLine("AddCombatant 03:1000000A:Alice:18:100:extra");
        Assert(changes == 2 && original.JobId == 0 && tracker.Snapshot().Single().JobId == 24, "late job lookup, stable snapshot and duplicate suppression");
        tracker.ProcessLine("AddCombatant 03:1000000A:New name:13");
        Assert(changes == 3 && tracker.Snapshot().Single().TargetName == "New name", "combatant name and job changes are visible");
        tracker.ProcessLine(BindB);
        tracker.ProcessLine("SignMarker 1D:Update:0:1:Source:1000000B:Bob");
        tracker.ProcessLine(DeleteA);
        tracker.ProcessLine("29|t|Delete|5|1|Source|1000000B|Bob|hash");
        tracker.ProcessLine("04|t|1000000A|New name");
        Assert(tracker.Snapshot().Single().TargetId == 0x1000000B && changes == 5, "marker move replaces old binding; late deletes do not erase new binding");
        tracker.ProcessLine("29|t|Delete|0|1|Source|bad-id|Bob");
        tracker.ProcessLine("29|t|Delete|invalid|1|Source|1000000B|Bob");
        tracker.ProcessLine("29|t|Delete|0|1|Source|1000000B");
        tracker.ProcessLine("21|t|29|t|Delete|0|1|Source|1000000B|Bob");
        Assert(changes == 5, "invalid, truncated and unrelated events cannot delete Attack 1");
        tracker.ProcessLine("SignMarker 1D:Delete:0:1:Source:E0000000:");
        Assert(changes == 6 && tracker.Snapshot().Count == 0, "code-only delete with no target");
        tracker.ProcessLine(AddA);
        tracker.ProcessLine(BindB);
        tracker.ProcessLine("29|t|Delete||1|Source|1000000B|Bob");
        Assert(tracker.Snapshot().Single().MarkerCode == 0, "target-only delete leaves Attack 1 intact");
        tracker.ProcessLine("RemoveCombatant 04:1000000A:Alice");
        Assert(tracker.Snapshot().Count == 0, "despawn removes the assignment");
        foreach (var reset in new[] { "01|t", "02|t", "250|t", "Territory 01:", "ChangePrimaryPlayer 02:", "Process 00:" })
        {
            tracker.ProcessLine("03|t|1000000A|Alice|13|100");
            tracker.ProcessLine(AddA);
            tracker.ProcessLine(reset);
            Assert(tracker.Snapshot().Count == 0, "clear markers: " + reset);
            tracker.ProcessLine(AddA);
            Assert(tracker.Snapshot().Single().JobId == 0, "clear combatants: " + reset);
            tracker.ProcessLine(DeleteA);
        }
        RunConcurrentMarkerTests();
        RunOverlayBurstTests();
    }

    private static void RunConcurrentMarkerTests()
    {
        var tracker = new MarkerStateTracker();
        Parallel.For(0, 8, worker =>
        {
            for (var i = 0; i < 500; i++)
            {
                int code = (worker + i) % 17;
                var target = "1000000" + ((worker + i * 3) % 8);
                tracker.ProcessLine("29|t|Add|" + code + "|1|Source|" + target + "|Name");
                if (i % 4 == 0) tracker.ProcessLine("04|t|" + target);
                if (i % 11 == 0) tracker.ProcessLine("29|t|Delete|" + code + "|1|Source|" + target + "|Name");
                var snapshot = tracker.Snapshot();
                if (snapshot.Select(x => x.MarkerCode).Distinct().Count() != snapshot.Count ||
                    snapshot.Select(x => x.TargetId).Distinct().Count() != snapshot.Count)
                    throw new Exception("Duplicate marker or target in concurrent snapshot.");
            }
        });
        for (int i = 0; i < 8; i++) tracker.ProcessLine("04|t|1000000" + i);
        Assert(tracker.Snapshot().Count == 0, "parallel changes and snapshots keep target and marker indexes consistent");
    }

    private static void RunOverlayBurstTests()
    {
        var tracker = new MarkerStateTracker();
        var settings = new PluginSettings { Language = "en", HideWhenEmpty = false };
        var rows = typeof(OverlayForm).GetField("rows", BindingFlags.Instance | BindingFlags.NonPublic);
        // Child form inside an unshown host: real UI dispatch without a desktop window.
        using (var host = new Panel())
        using (var form = new OverlayForm(settings, tracker) { TopLevel = false })
        {
            host.Controls.Add(form);
            Func<List<MarkerAssignment>> snapshot = () => (List<MarkerAssignment>)rows.GetValue(form);
            form.ApplySettings(settings);
            Application.DoEvents();
            tracker.ProcessLine("03|t|1000000A|Alice|18|100");
            tracker.ProcessLine("03|t|1000000B|Bob|13|100");
            tracker.ProcessLine(BindB);
            tracker.ProcessLine(AddA);
            Assert(snapshot().Count == 2 && snapshot()[0].MarkerCode == 0, "UI thread updates synchronously with marker sort");
            settings.SortMode = SortMode.RoleFirst;
            form.ApplySettings(settings);
            Assert(snapshot()[0].JobId == 19, "role sort keeps tank first");
            settings.SortMode = SortMode.JobFirst;
            settings.JobPriorities.Single(p => p.Key == "WHM").Value = 1;
            form.ApplySettings(settings);
            Assert(snapshot()[0].JobId == 24, "custom job priority is applied");
            int invalidations = 0;
            form.Invalidated += (s, e) => invalidations++;
            Task.Run(() =>
            {
                for (int i = 0; i < 500; i++)
                {
                    tracker.ProcessLine(DeleteA);
                    tracker.ProcessLine(AddA);
                }
                tracker.ProcessLine(DeleteA);
            }).GetAwaiter().GetResult();
            Application.DoEvents();
            Assert(snapshot().Single().MarkerCode == 5 && invalidations == 1,
                "1001 background changes schedule one refresh including the last delete: " + invalidations);
            settings.OverlayEnabled = false;
            form.ApplySettings(settings);
            tracker.ProcessLine(AddA);
            Assert(snapshot().Count == 0, "disabled overlay does not build hidden rows");
            settings.OverlayEnabled = true;
            settings.HideWhenEmpty = true;
            form.ApplySettings(settings);
            Assert(snapshot().Count == 2, "re-enabling takes a fresh snapshot");
            Task.Run(() => tracker.ProcessLine(DeleteA)).GetAwaiter().GetResult();
            settings.Locked = true;
            form.ApplySettings(settings);
            Application.DoEvents();
            Assert(snapshot().Single().MarkerCode == 5, "recreating a locked handle retains a pending delete");
            Task.Run(() => tracker.Clear()).GetAwaiter().GetResult();
            Application.DoEvents();
            Assert(snapshot().Count == 0 && !form.Visible, "clear hides the empty overlay");
            Task.Run(() => tracker.ProcessLine(AddA)).GetAwaiter().GetResult();
            form.Dispose();
            Task.Run(() => tracker.ProcessLine(DeleteA)).GetAwaiter().GetResult();
            Application.DoEvents();
            Assert(form.IsDisposed && snapshot().Count == 0, "pending refresh cannot reopen disposed overlay");
        }
    }
}
