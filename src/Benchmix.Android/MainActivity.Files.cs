using Android.App;
using Android.Content;
using Android.Provider;
using Android.Util;
using Android.Widget;
using Benchmix.Engine.Audio;
using Benchmix.Mobile;
using Benchmix.Phone.Platform;

namespace Benchmix.Phone;

// Songs in and exports out. Both go through Android's own file picker: it shows OneDrive beside
// the phone's storage, and hands the app exactly the one file chosen, so the app needs no
// permission and no account of its own.
public partial class MainActivity
{
    private const int RequestOpen = 41, RequestSave = 42;

    private string? _exportedFile;              // rendered and waiting for somewhere to be saved
    private string _exportedName = "";

    private static readonly string[] FormatLabels = { "WAV, 32-bit float", "WAV, 24-bit", "WAV, 16-bit" };
    private static readonly RenderFormat[] Formats = { RenderFormat.Float32, RenderFormat.Pcm24, RenderFormat.Pcm16 };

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
            else DiscardExport("Export cancelled: nothing was saved.");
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
            Log.Info(LogTag, $"opened {name} at {rate} Hz, {editor.LengthSeconds:0.000}s, output {(editor.Session.Engine.IsOffline ? "NOT opened" : "opened")}");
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
        try
        {
            CloseEditor();
            var editor = await PhoneEditor.OpenAsync(projectFile, r => new AndroidOutput(r));
            EndBusy(busy.Dialog);
            ShowEditor(editor);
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

    private void Export()
    {
        var editor = _editor;
        if (editor is null || _busy) return;
        if (editor.NothingToExport() is { } why) { Alert("Nothing to export", why); return; }

        // The desktop Render box's types, in its order, 32-bit float first; the last one used is offered first next time.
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

    /// <summary>Renders into the app's cache, then asks where the file should go.</summary>
    private async Task RenderForExportAsync(RenderFormat format)
    {
        var editor = _editor;
        if (editor is null || _busy) return;
        var busy = ShowBusy("Exporting…");
        busy.Bar.Indeterminate = false;
        try
        {
            string folder = System.IO.Path.Combine(CacheDir!.AbsolutePath, "export");
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
            _exportedName = ProjectLibrary.Safe(_title.Text ?? "Song") + " (edit).wav";
            string file = System.IO.Path.Combine(folder, "export.wav");
            var progress = new Progress<double>(p => busy.Bar.Progress = (int)(p * 1000));
            var result = await editor.RenderAsync(file, format, progress);
            _exportedFile = file;
            EndBusy(busy.Dialog);
            Log.Info(LogTag, $"exported {result.Seconds:0.000}s ({result.Frames} frames) as {format}");

            var intent = new Intent(Intent.ActionCreateDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType("audio/x-wav");
            intent.PutExtra(Intent.ExtraTitle, _exportedName);
            StartActivityForResult(intent, RequestSave);
        }
        catch (Exception ex)
        {
            EndBusy(busy.Dialog);
            DiscardExport("");
            Alert("Could not export", ex.Message);
        }
    }

    /// <summary>Copies the rendered file to wherever the picker was pointed: OneDrive, or the phone.</summary>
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
            DiscardExport("");
        }
        catch (Exception ex)
        {
            EndBusy(busy.Dialog);
            Alert("Could not save there", ex.Message + "\n\nThe export is still ready: press Export again to choose another place.");
        }
    }

    private void DiscardExport(string say)
    {
        try { if (_exportedFile is not null && File.Exists(_exportedFile)) File.Delete(_exportedFile); } catch { }
        _exportedFile = null;
        if (say.Length > 0) Toast.MakeText(this, say, ToastLength.Short)!.Show();
    }
}
