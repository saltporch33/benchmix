using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Util;
using Android.Widget;
using Benchmix.Mobile;
using Benchmix.Phone.Platform;

namespace Benchmix.Phone;

// The self-check: the app measuring itself on the phone it is on, and saying what it found.
// It makes no sound: the one check that plays does so with the master at zero.
public partial class MainActivity
{
    // One self-check at a time in the whole app, not per screen: if Android makes the screen again
    // while one runs, the new screen must not start a second in the same folder, which the first then
    // deletes under it (2026-12-18, on the hidden tablet on GitHub's machines: two exports' files
    // "not found" mid-check).
    private static bool _checking;

    private async void RunSelfCheck()
    {
        if (_busy || _checking) return;
        _checking = true;
        _editor?.Pause();

        var text = new TextView(this) { Text = "Checking, without a sound. About half a minute.\n" };
        text.SetTextColor(Ui.Text);
        text.SetTextSize(ComplexUnitType.Sp, 13);
        text.Typeface = Typeface.Monospace;
        int pad = Ui.DpInt(this, 16);
        text.SetPadding(pad, pad, pad, pad);
        text.SetTextIsSelectable(true);
        var scroll = new ScrollView(this);
        scroll.AddView(text);

        string report = "";
        var dialog = new AlertDialog.Builder(this)
            .SetTitle("Self-check")!
            .SetView(scroll)!
            .SetCancelable(false)!
            .SetPositiveButton("Close", (_, _) => { })!
            .SetNeutralButton("Share report", (_, _) => Share(report))!
            .Create()!;
        dialog.Show();

        IReadOnlyList<SelfCheck.Line> lines;
        try
        {
            string work = System.IO.Path.Combine(CacheDir!.AbsolutePath, "selfcheck");
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            string? fixture = await Task.Run(() => CopyAsset("selfcheck-tone.mp3", work));

            void Show(SelfCheck.Line line)
            {
                Log.Info(LogTag, line.ToString());
                RunOnUiThread(() => text.Append("\n" + line + "\n"));
            }
            var all = (await SelfCheck.RunAsync(new SelfCheck.Options
            {
                WorkFolder = work,
                Output = rate => new AndroidOutput(rate),
                Mp3Fixture = fixture,
                DecodedCopyOf = DecodedCopy.PathFor,
                OnLine = Show,
            })).ToList();
            var handed = await Task.Run(HandOverCheck);
            Show(handed);
            all.Add(handed);
            lines = all;
            try { Directory.Delete(work, true); } catch { }
        }
        catch (Exception ex)
        {
            lines = new[] { new SelfCheck.Line("The self-check itself", SelfCheck.Outcome.Fail, ex.Message) };
            Log.Error(LogTag, lines[0].ToString());
        }

        bool passed = SelfCheck.Passed(lines.ToList());
        string verdict = passed ? "VERDICT PASS" : "VERDICT FAIL";
        string device = $"{Android.OS.Build.Manufacturer} {Android.OS.Build.Model}, Android {Android.OS.Build.VERSION.Release}, Benchmix {VersionName()}";
        report = $"Benchmix self-check\n{device}\n\n{string.Join("\n\n", lines.Select(l => l.ToString()))}\n\n{verdict}\n\n"
               + "These are measurements. Nobody has listened to anything here.";
        text.Text = report;
        Log.Info(LogTag, $"{verdict} ({lines.Count(l => l.Outcome == SelfCheck.Outcome.Pass)} passed, "
                       + $"{lines.Count(l => l.Outcome == SelfCheck.Outcome.Fail)} failed, {lines.Count(l => l.Outcome == SelfCheck.Outcome.NotRun)} not run) on {device}");
        _checking = false;
    }

    /// <summary>
    /// The way an export reaches another app (2026-12-05): a file put where exports go is read back
    /// through the address another app is given, its name and size as that app is told them. This
    /// reads it from inside the app; that the OneDrive app takes it is not something the phone can
    /// check by itself.
    /// </summary>
    private SelfCheck.Line HandOverCheck()
    {
        const string name = "Benchmix self-check (handover).wav";
        string folder = ExportProvider.FolderOf(this);
        string path = System.IO.Path.Combine(folder, name);
        try
        {
            Directory.CreateDirectory(folder);
            var bytes = new byte[70_001];
            new Random(431).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            var uri = ExportProvider.UriFor(name);

            byte[] back;
            using (var input = ContentResolver!.OpenInputStream(uri) ?? throw new IOException("nothing came back for the export's address"))
            using (var copy = new MemoryStream())
            {
                input.CopyTo(copy);
                back = copy.ToArray();
            }
            string? shownName = null;
            long shownSize = -1;
            using (var cursor = ContentResolver!.Query(uri, null, null, null, null))
            {
                if (cursor is not null && cursor.MoveToFirst())
                {
                    shownName = cursor.GetString(cursor.GetColumnIndex(Android.Provider.IOpenableColumns.DisplayName));
                    shownSize = cursor.GetLong(cursor.GetColumnIndex(Android.Provider.IOpenableColumns.Size));
                }
            }
            string? type = ContentResolver!.GetType(uri);
            bool same = back.AsSpan().SequenceEqual(bytes);
            bool ok = same && shownName == name && shownSize == bytes.Length && type == "audio/wav";
            return new SelfCheck.Line("An export can be handed to another app", ok ? SelfCheck.Outcome.Pass : SelfCheck.Outcome.Fail,
                $"{back.Length:N0} bytes read back through its address, {(same ? "every one the same" : "and they DIFFER")}; "
              + $"named \"{shownName}\", {shownSize:N0} bytes, {type}");
        }
        catch (Exception ex)
        {
            return new SelfCheck.Line("An export can be handed to another app", SelfCheck.Outcome.Fail, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    /// <summary>A file that ships inside the app, copied out to where a path can reach it. Null when the build left it out.</summary>
    private string? CopyAsset(string name, string folder)
    {
        try
        {
            using var input = Assets!.Open(name);
            string path = System.IO.Path.Combine(folder, name);
            using var output = File.Create(path);
            input.CopyTo(output);
            return path;
        }
        catch { return null; }
    }

    private void Share(string text)
    {
        if (text.Length == 0) return;
        var send = new Intent(Intent.ActionSend);
        send.SetType("text/plain");
        send.PutExtra(Intent.ExtraSubject, "Benchmix self-check");
        send.PutExtra(Intent.ExtraText, text);
        try { StartActivity(Intent.CreateChooser(send, "Share the report")); }
        catch (Exception ex) { Alert("Could not share", ex.Message); }
    }
}
