using Android.App;
using Android.Content;
using Android.Provider;
using Android.Util;
using Android.Widget;
using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using Benchmix.Phone.Platform;

namespace Benchmix.Phone;

// Songs in and exports out. A song comes in through Android's own file picker: it shows OneDrive
// beside the phone's storage, and hands the app exactly the one file chosen. An export goes out
// by being sent to another app (the OneDrive app, or any other), or through Android's Save box
// into a folder on the phone (2026-12-05: OneDrive does not offer itself in the Save box). Either
// way the app needs no permission and no account of its own.
public partial class MainActivity
{
    private const int RequestOpen = 41, RequestSave = 42;

    private string? _exportedFile;              // the newest export, rendered and kept until the next
    private string _exportedName = "";

    private static readonly string[] FormatLabels = { "WAV, 32-bit float", "WAV, 24-bit", "WAV, 16-bit", "MP3, 320 kbps" };
    private static readonly RenderFormat[] Formats = { RenderFormat.Float32, RenderFormat.Pcm24, RenderFormat.Pcm16, RenderFormat.Mp3 };

    private void PickSong()
    {
        if (_busy) return;
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("audio/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "audio/*", "application/ogg" });
        try { StartActivityForResult(intent, RequestOpen); }
        catch (Exception ex) { Alert("Could not open the file picker", ex.Message); }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        var uri = data?.Data;
        if (requestCode == RequestOpen)
        {
            if (resultCode == Result.Ok && uri is not null) _ = ImportAsync(uri);
        }
        else if (requestCode == RequestSave)
        {
            if (resultCode == Result.Ok && uri is not null) _ = SaveExportAsync(uri);
            else Toast.MakeText(this, "Not saved. The export is kept: ⋮ > Send the export again.", ToastLength.Long)!.Show();
        }
    }

    /// <summary>The name the picker shows for a file: what the project is called after.</summary>
    private string DisplayName(Android.Net.Uri uri)
    {
        try
        {
            using var cursor = ContentResolver!.Query(uri, new[] { IOpenableColumns.DisplayName }, null, null, null);
            if (cursor is not null && cursor.MoveToFirst() && cursor.GetString(0) is { Length: > 0 } name) return name;
        }
        catch { }
        return uri.LastPathSegment ?? "Song";
    }

    private Task ImportAsync(Android.Net.Uri uri)
        => ImportAsync(DisplayName(uri), () => ContentResolver!.OpenInputStream(uri) ?? throw new IOException("Android would not hand that file over."));

    /// <summary>
    /// Copies the song into a new project's folder, reads its rate, and opens it. The project runs
    /// at the song's own rate from then on.
    /// </summary>
    private async Task ImportAsync(string name, Func<Stream> open)
    {
        if (_busy) return;
        var busy = ShowBusy($"Opening {name}…");
        ProjectLibrary.NewProject? made = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            CloseEditor();
            made = _library.Create(name, DateTime.Now);
            var target = made;
            int rate = await Task.Run(() =>
            {
                using (var input = open())
                using (var output = File.Create(target.SongFile))
                    input.CopyTo(output);
                return SongProbe.Of(target.SongFile).Rate;
            });
            var editor = await PhoneEditor.CreateAsync(made.ProjectFile, made.SongFile, System.IO.Path.GetFileNameWithoutExtension(name),
                                                       rate, r => new AndroidOutput(r));
            EndBusy(busy.Dialog);
            ShowEditor(editor);
            Log.Info(LogTag, $"opened {name} at {rate} Hz, {editor.LengthSeconds:0.000}s, output {(editor.Session.Engine.IsOffline ? "NOT opened" : "opened")}, in {clock.Elapsed.TotalSeconds:0.00}s");
            if (editor.Session.Engine.IsOffline) Alert("No sound", "The phone would not open a sound output, so this project is silent for now. Editing and export still work.");
        }
        catch (Exception ex)
        {
            EndBusy(busy.Dialog);
            if (made is not null) { try { Directory.Delete(made.Folder, true); } catch { } }
            ShowLibrary();
            Alert("Could not open that file", ex.Message);
        }
    }

    private async Task OpenProjectAsync(string projectFile)
    {
        if (_busy) return;
        var busy = ShowBusy("Opening…");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            CloseEditor();
            var editor = await PhoneEditor.OpenAsync(projectFile, r => new AndroidOutput(r));
            EndBusy(busy.Dialog);
            ShowEditor(editor);
            Log.Info(LogTag, $"reopened {System.IO.Path.GetFileName(projectFile)}, {editor.LengthSeconds:0.000}s, in {clock.Elapsed.TotalSeconds:0.00}s");
        }
        catch (Exception ex)
        {
            EndBusy(busy.Dialog);
            _prefs.Edit()!.Remove("open")!.Apply();
            ShowLibrary();
            Alert("Could not open that project", ex.Message);
        }
    }

    // ---------------------------------------------------------------- export

    /// <summary>The OneDrive app's package. Sending it a file opens its own "upload to" screen.</summary>
    private const string OneDrivePackage = "com.microsoft.skydrive";

    private void Export()
    {
        var editor = _editor;
        if (editor is null || _busy) return;
        if (editor.NothingToExport() is { } why) { Alert("Nothing to export", why); return; }

        // The desktop Render box's types, in its order, 32-bit float first and MP3 fourth; the last
        // one used is offered first next time.
        int choice = Math.Clamp(_prefs.GetInt("exportFormat", 0), 0, Formats.Length - 1);
        new AlertDialog.Builder(this)
            .SetTitle("Export what you hear as")!
            .SetSingleChoiceItems(FormatLabels, choice, (_, e) => choice = e.Which)!
            .SetPositiveButton("Export", (_, _) =>
            {
                _prefs.Edit()!.PutInt("exportFormat", choice)!.Apply();
                _ = RenderForExportAsync(Formats[choice]);
            })!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .Show();
    }

    /// <summary>
    /// Renders into the app's export folder, under the name it will have wherever it goes, then
    /// asks where it should go. Only the newest export is kept there: an app it was sent to has
    /// taken its copy by the time another is made.
    /// </summary>
    private async Task RenderForExportAsync(RenderFormat format)
    {
        var editor = _editor;
        if (editor is null || _busy) return;
        var busy = ShowBusy(format == RenderFormat.Mp3 ? "Exporting an MP3…" : "Exporting…");
        busy.Bar.Indeterminate = false;
        try
        {
            string folder = ExportProvider.FolderOf(this);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
            _exportedName = ProjectLibrary.Safe(_title.Text ?? "Song") + " (edit)" + (format == RenderFormat.Mp3 ? ".mp3" : ".wav");
            string file = System.IO.Path.Combine(folder, _exportedName);
            var progress = new Progress<double>(p => busy.Bar.Progress = (int)(p * 1000));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var result = await editor.RenderAsync(file, format, progress);
            _exportedFile = file;
            EndBusy(busy.Dialog);
            Log.Info(LogTag, $"exported {result.Seconds:0.000}s ({result.Frames} frames) as {format} in {clock.Elapsed.TotalSeconds:0.00}s: {new FileInfo(file).Length} bytes");
            OfferExport();
        }
        catch (Exception ex)
        {
            EndBusy(busy.Dialog);
            _exportedFile = null;
            Alert("Could not export", ex.Message);
        }
    }

    /// <summary>The newest export, if it is still there: what ⋮ > Send the export again offers.</summary>
    private bool HaveExport => _exportedFile is not null && File.Exists(_exportedFile);

    /// <summary>
    /// Where the export goes: to the OneDrive app (which asks for the folder), to any other app the
    /// phone offers, or into a folder on the phone through Android's Save box.
    /// </summary>
    private void OfferExport()
    {
        if (!HaveExport) return;
        long bytes = new FileInfo(_exportedFile!).Length;
        new AlertDialog.Builder(this)
            .SetTitle("Exported")!
            .SetMessage($"{_exportedName}, {Ui.Megabytes(bytes)}.\n\nOneDrive: the OneDrive app opens and asks which folder it goes in.")!
            .SetPositiveButton("OneDrive", (_, _) => SendExport(OneDrivePackage))!
            .SetNeutralButton("Other app", (_, _) => SendExport(null))!
            .SetNegativeButton("Save on phone", (_, _) => SaveExportOnPhone())!
            .Show();
    }

    /// <summary>Sends the export to one app, or offers every app that takes a file when <paramref name="package"/> is null.</summary>
    private void SendExport(string? package)
    {
        if (!HaveExport) { Alert("Nothing to send", "The export is no longer there. Export again."); return; }
        var uri = ExportProvider.UriFor(_exportedName);
        var send = new Intent(Intent.ActionSend);
        send.SetType(ExportProvider.MimeOf(_exportedName));
        send.PutExtra(Intent.ExtraStream, uri);
        send.PutExtra(Intent.ExtraTitle, _exportedName);
        send.ClipData = ClipData.NewRawUri(_exportedName, uri);
        send.AddFlags(ActivityFlags.GrantReadUriPermission);
        try
        {
            if (package is null) StartActivity(Intent.CreateChooser(send, "Send the export to"));
            else
            {
                send.SetPackage(package);
                StartActivity(send);
            }
            Log.Info(LogTag, $"sent {_exportedName} to {package ?? "the share sheet"}");
        }
        catch (ActivityNotFoundException)
        {
            Alert("OneDrive is not here", "The OneDrive app is not on this phone, or does not take files from other apps. Other app lists every app that does.");
        }
        catch (Exception ex)
        {
            Alert("Could not send the export", ex.Message);
        }
    }

    /// <summary>Android's Save box, for a folder on the phone itself.</summary>
    private void SaveExportOnPhone()
    {
        if (!HaveExport) { Alert("Nothing to save", "The export is no longer there. Export again."); return; }
        var intent = new Intent(Intent.ActionCreateDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType(ExportProvider.MimeOf(_exportedName));
        intent.PutExtra(Intent.ExtraTitle, _exportedName);
        StartActivityForResult(intent, RequestSave);
    }

    /// <summary>Copies the export to wherever the Save box was pointed.</summary>
    private async Task SaveExportAsync(Android.Net.Uri uri)
    {
        string? file = _exportedFile;
        if (file is null || !File.Exists(file)) { Alert("Could not save", "The exported file is no longer there. Export again."); return; }
        var busy = ShowBusy("Saving…");
        try
        {
            long bytes = await Task.Run(() =>
            {
                using var input = File.OpenRead(file);
                using var output = ContentResolver!.OpenOutputStream(uri, "w") ?? throw new IOException("Android would not open that place for writing.");
                input.CopyTo(output);
                output.Flush();
                return input.Length;
            });
            EndBusy(busy.Dialog);
            string saved = DisplayName(uri);
            Toast.MakeText(this, $"Saved {saved} ({Ui.Megabytes(bytes)})", ToastLength.Long)!.Show();
            Log.Info(LogTag, $"saved {saved}, {bytes} bytes");
        }
        catch (Exception ex)
        {
            EndBusy(busy.Dialog);
            Alert("Could not save there", ex.Message + "\n\nThe export is still ready: ⋮ > Send the export again.");
        }
    }
}
