using Android.Content;
using Android.Database;
using Android.OS;
using Android.Provider;

namespace Benchmix.Phone.Platform;

/// <summary>
/// Hands a finished export to another app (2026-12-05): to the OneDrive app, which then asks which
/// folder it goes in, or to any other app the phone offers. His report on milestone 1: the Save box
/// showed only the phone's own folders, never OneDrive (OneDrive's app does not offer itself as a
/// place to save into). It does take files sent to it, as every share does.
///
/// <para>
/// It serves the newest export and nothing else, read-only, to an app the export was sent to: it is
/// not exported, and Android lets the app read the one file named in what was sent, for as long as
/// that app's screen is open. The app still asks for no permissions and cannot use the network.
/// </para>
/// </summary>
[ContentProvider(new[] { Authority }, Name = "io.github.saltporch33.benchmix.ExportProvider", Exported = false, GrantUriPermissions = true)]
internal sealed class ExportProvider : ContentProvider
{
    public const string Authority = "io.github.saltporch33.benchmix.exports";

    /// <summary>The folder exports are rendered into: the app's cache, which Android may clear when space runs short.</summary>
    public static string FolderOf(Context context) => Path.Combine(context.CacheDir!.AbsolutePath, "export");

    /// <summary>The address another app reads an export by.</summary>
    public static Android.Net.Uri UriFor(string fileName)
        => Android.Net.Uri.Parse($"content://{Authority}/{Android.Net.Uri.Encode(fileName)}")!;

    public static string MimeOf(string name)
        => name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ? "audio/mpeg" : "audio/wav";

    public override bool OnCreate() => true;

    /// <summary>The export a request names: a file directly in the export folder, never anything else.</summary>
    private Java.IO.File? FileFor(Android.Net.Uri uri)
    {
        string? name = uri.LastPathSegment;
        if (Context is null || string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains('\\') || name.StartsWith('.')) return null;
        var file = new Java.IO.File(FolderOf(Context), name);
        return file.Exists() && file.IsFile ? file : null;
    }

    public override ICursor? Query(Android.Net.Uri uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder)
    {
        var file = FileFor(uri);
        if (file is null) return null;
        var columns = projection ?? new[] { IOpenableColumns.DisplayName, IOpenableColumns.Size };
        var cursor = new MatrixCursor(columns, 1);
        var row = new Java.Lang.Object?[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            if (columns[i] == IOpenableColumns.DisplayName) row[i] = new Java.Lang.String(file.Name);
            else if (columns[i] == IOpenableColumns.Size) row[i] = Java.Lang.Long.ValueOf(file.Length());
        }
        cursor.AddRow(row);
        return cursor;
    }

    public override string? GetType(Android.Net.Uri uri) => uri.LastPathSegment is { } name ? MimeOf(name) : null;

    public override ParcelFileDescriptor? OpenFile(Android.Net.Uri uri, string mode)
    {
        if (mode != "r") throw new Java.Lang.SecurityException("An export can only be read.");
        var file = FileFor(uri) ?? throw new Java.IO.FileNotFoundException("That export is no longer there.");
        return ParcelFileDescriptor.Open(file, ParcelFileMode.ReadOnly);
    }

    public override Android.Net.Uri? Insert(Android.Net.Uri uri, ContentValues? values) => null;

    public override int Delete(Android.Net.Uri uri, string? selection, string[]? selectionArgs) => 0;

    public override int Update(Android.Net.Uri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;
}
