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
    private bool _checking;

    private async void RunSelfCheck()
    {
        if (_busy || _checking) return;
        _checking = true;
        _editor?.Pause();

        var text = new TextView(this) { Text = "Checking, without a sound. About ten seconds.\n" };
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

            lines = await SelfCheck.RunAsync(new SelfCheck.Options
            {
                WorkFolder = work,
                Output = rate => new AndroidOutput(rate),
                Mp3Fixture = fixture,
                OnLine = line =>
                {
                    Log.Info(LogTag, line.ToString());
                    RunOnUiThread(() => text.Append("\n" + line + "\n"));
                },
            });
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
