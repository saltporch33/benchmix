using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using Benchmix.Mobile;
using Benchmix.Phone.Platform;
using Orientation = Android.Widget.Orientation;

namespace Benchmix.Phone;

/// <summary>
/// The whole app: a list of projects, and the editor for one of them. Plain Android widgets around
/// the one hand-drawn timeline. Everything it knows about editing it asks <see cref="PhoneEditor"/>.
/// </summary>
[Activity(Name = "io.github.saltporch33.benchmix.MainActivity", Label = "Benchmix", MainLauncher = true, Exported = true,
          ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout
                               | ConfigChanges.SmallestScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden
                               | ConfigChanges.UiMode | ConfigChanges.Density | ConfigChanges.FontScale)]
public partial class MainActivity : Activity
{
    public const string LogTag = "BenchmixCheck";

    private ProjectLibrary _library = null!;
    private PhoneEditor? _editor;
    private ISharedPreferences _prefs = null!;
    private readonly Handler _handler = new(Looper.MainLooper!);
    private bool _busy;
    private bool _trace;
    private string _lastTrace = "";

    private FrameLayout _root = null!;
    private LinearLayout _libraryScreen = null!, _projectRows = null!, _editorScreen = null!;
    private TimelineView _timeline = null!;
    private TextView _title = null!, _clock = null!, _status = null!, _undoHint = null!;
    private Button _play = null!, _undo = null!, _redo = null!, _snap = null!, _select = null!, _loop = null!, _paste = null!;
    private LinearLayout _toolRows = null!;
    private LinearLayout[] _buttonRows = null!;

    private NoisyReceiver? _noisy;
    private PlaybackFocus? _focus;
    private bool _wasPlaying;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _prefs = GetPreferences(FileCreationMode.Private)!;
        _library = new ProjectLibrary(System.IO.Path.Combine(FilesDir!.AbsolutePath, "projects"));
        _focus = new PlaybackFocus(this, () => _editor?.Pause());
        _trace = Intent?.GetBooleanExtra("trace", false) == true;
        BuildScreens();
        ShowLibrary();

        if (Intent?.GetBooleanExtra("selfcheck", false) == true) RunSelfCheck();
        else if (_prefs.GetString("open", null) is { Length: > 0 } last && File.Exists(last)) _ = OpenProjectAsync(last);

        _handler.PostDelayed(Tick, 250);
    }

    // ---------------------------------------------------------------- the screens

    private void BuildScreens()
    {
        _root = new FrameLayout(this);
        _root.SetBackgroundColor(Ui.Background);
        _root.SetOnApplyWindowInsetsListener(new InsetPadding());
        SetContentView(_root);

        // ---- the list of projects ----
        _libraryScreen = new LinearLayout(this) { Orientation = Orientation.Vertical };
        int pad = Ui.DpInt(this, 16);
        _libraryScreen.SetPadding(pad, pad, pad, pad);

        var heading = new TextView(this) { Text = "Benchmix" };
        heading.SetTextColor(Ui.Text);
        heading.SetTextSize(ComplexUnitType.Sp, 26);
        _libraryScreen.AddView(heading);

        var open = Ui.MakeButton(this, "Open a song", PickSong);
        Ui.SetOn(open, true);
        var openParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        openParams.SetMargins(0, pad, 0, pad / 2);
        _libraryScreen.AddView(open, openParams);

        var hint = new TextView(this) { Text = "A song you open is copied into the app; the original is never changed. Hold a project to delete it." };
        hint.SetTextColor(Ui.Dim);
        hint.SetTextSize(ComplexUnitType.Sp, 13);
        _libraryScreen.AddView(hint);

        var scroll = new ScrollView(this);
        _projectRows = new LinearLayout(this) { Orientation = Orientation.Vertical };
        scroll.AddView(_projectRows);
        var scrollParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f);
        scrollParams.SetMargins(0, pad / 2, 0, 0);
        _libraryScreen.AddView(scroll, scrollParams);

        var foot = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        foot.SetGravity(GravityFlags.CenterVertical);
        foot.AddView(Ui.MakeButton(this, "Self-check", RunSelfCheck), Ui.Spaced(this));
        foot.AddView(Ui.MakeButton(this, "About", ShowAbout), Ui.Spaced(this));
        var version = new TextView(this) { Text = "v" + VersionName() };
        version.SetTextColor(Ui.Dim);
        version.SetTextSize(ComplexUnitType.Sp, 12);
        version.Gravity = GravityFlags.End;
        foot.AddView(version, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _libraryScreen.AddView(foot);

        // ---- the editor ----
        _editorScreen = new LinearLayout(this) { Orientation = Orientation.Vertical };

        var top = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        top.SetGravity(GravityFlags.CenterVertical);
        top.AddView(Ui.MakeButton(this, "‹", CloseEditorToLibrary, "Projects"), Ui.Spaced(this));
        _title = new TextView(this);
        _title.SetTextColor(Ui.Text);
        _title.SetTextSize(ComplexUnitType.Sp, 16);
        _title.SetSingleLine(true);
        _title.Ellipsize = TextUtils.TruncateAt.End;
        top.AddView(_title, Ui.Spaced(this, 0, 1f));
        _undo = Ui.MakeButton(this, "↶", async () => { if (_editor is not null && !_busy) await _editor.UndoAsync(); }, "Undo");
        _redo = Ui.MakeButton(this, "↷", async () => { if (_editor is not null && !_busy) await _editor.RedoAsync(); }, "Redo");
        var more = Ui.MakeButton(this, "⋮", ShowMenu, "More");
        top.AddView(_undo, Ui.Spaced(this));
        top.AddView(_redo, Ui.Spaced(this));
        top.AddView(more, Ui.Spaced(this));
        foreach (var sign in new[] { _undo, _redo, more }) sign.SetTextSize(ComplexUnitType.Sp, 22);
        _editorScreen.AddView(top);

        var info = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        info.SetGravity(GravityFlags.CenterVertical);
        info.SetPadding(Ui.DpInt(this, 10), 0, Ui.DpInt(this, 10), Ui.DpInt(this, 4));
        _clock = new TextView(this) { Text = "0:00.0" };
        _clock.SetTextColor(Ui.Playhead);
        _clock.SetTextSize(ComplexUnitType.Sp, 18);
        _clock.Typeface = Typeface.Monospace;
        info.AddView(_clock);
        _status = new TextView(this);
        _status.SetTextColor(Ui.Dim);
        _status.SetTextSize(ComplexUnitType.Sp, 13);
        _status.SetMaxLines(2);
        _status.Ellipsize = TextUtils.TruncateAt.End;
        var statusParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        statusParams.SetMargins(Ui.DpInt(this, 12), 0, Ui.DpInt(this, 8), 0);
        info.AddView(_status, statusParams);
        _undoHint = new TextView(this);
        _undoHint.SetTextColor(Ui.Dim);
        _undoHint.SetTextSize(ComplexUnitType.Sp, 12);
        _undoHint.SetSingleLine(true);
        info.AddView(_undoHint);
        _editorScreen.AddView(info);

        _timeline = new TimelineView(this) { Moved = RefreshClock };
        _editorScreen.AddView(_timeline, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // Three rows of buttons (milestone 3): playing and cutting; several clips at once; and the
        // switches and the zoom. In one line when the phone is turned on its side, where width is
        // plentiful and height is not; what does not fit there scrolls sideways.
        var tools = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        tools.SetGravity(GravityFlags.CenterVertical);
        _play = Ui.MakeButton(this, "▶", () => { if (!_busy) _editor?.TogglePlay(); }, "Play");
        _play.SetMinWidth(Ui.DpInt(this, 72));
        _play.SetMinimumWidth(Ui.DpInt(this, 72));
        _play.SetTextSize(ComplexUnitType.Sp, 20);
        tools.AddView(_play, Ui.Spaced(this));
        var back = Ui.MakeButton(this, "↩", () => { if (!_busy) _editor?.ReturnToPlayStart(); }, "Back to where play started");
        back.SetTextSize(ComplexUnitType.Sp, 22);
        tools.AddView(back, Ui.Spaced(this));
        tools.AddView(Ui.MakeButton(this, "Split", () => { if (!_busy) _editor?.SplitAtPlayhead(); }), Ui.Spaced(this));
        tools.AddView(Ui.MakeButton(this, "Delete", () => { if (!_busy) _editor?.DeleteSelection(); }), Ui.Spaced(this));
        tools.AddView(Ui.MakeButton(this, "Repeat", () => { if (!_busy) _editor?.RepeatSelection(); }), Ui.Spaced(this));

        // Several at once (milestone 3): Select lets a tap add a clip or take it out; Copy, Cut and
        // Paste act on what is selected, at the playhead, on the track last touched.
        var several = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        several.SetGravity(GravityFlags.CenterVertical);
        _select = Ui.MakeButton(this, "Select", ToggleSelect, "Select several");
        several.AddView(_select, Ui.Spaced(this));
        several.AddView(Ui.MakeButton(this, "Copy", () => { if (!_busy) _editor?.CopySelection(); }), Ui.Spaced(this));
        several.AddView(Ui.MakeButton(this, "Cut", () => { if (!_busy) _editor?.CutSelection(); }), Ui.Spaced(this));
        _paste = Ui.MakeButton(this, "Paste", () => { if (!_busy) _editor?.Paste(); });
        several.AddView(_paste, Ui.Spaced(this));
        several.AddView(Ui.MakeButton(this, "Censor", ShowCensor, "Censor the selected clip"), Ui.Spaced(this));

        // Zoom has buttons as well as the pinch: a pinch cannot be tried before the app is on a real
        // phone, and without a way to zoom no cut could be placed.
        var looks = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        looks.SetGravity(GravityFlags.CenterVertical);
        _snap = Ui.MakeButton(this, "Snap", ToggleSnap);
        looks.AddView(_snap, Ui.Spaced(this));
        _loop = Ui.MakeButton(this, "Loop", ToggleLoop);
        looks.AddView(_loop, Ui.Spaced(this));
        var zoomOut = Ui.MakeButton(this, "−", () => _timeline.ZoomBy(1 / 1.6), "Zoom out");
        var zoomIn = Ui.MakeButton(this, "+", () => _timeline.ZoomBy(1.6), "Zoom in");
        zoomOut.SetTextSize(ComplexUnitType.Sp, 22);
        zoomIn.SetTextSize(ComplexUnitType.Sp, 22);
        looks.AddView(zoomOut, Ui.Spaced(this));
        looks.AddView(zoomIn, Ui.Spaced(this));
        looks.AddView(Ui.MakeButton(this, "Fit", () => _timeline.Fit()), Ui.Spaced(this));

        _toolRows = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _toolRows.SetBackgroundColor(Ui.Panel);
        _buttonRows = new[] { tools, several, looks };
        ArrangeTools();
        var toolScroll = new HorizontalScrollView(this) { FillViewport = true, HorizontalScrollBarEnabled = false };
        toolScroll.SetBackgroundColor(Ui.Panel);
        toolScroll.AddView(_toolRows);
        _editorScreen.AddView(toolScroll);

        _root.AddView(_libraryScreen);
        _root.AddView(_editorScreen);
    }

    /// <summary>
    /// The three rows of buttons, side by side as far as they fit across the window, the rest on
    /// the next line: all in one line on a tablet on its side, two lines on a tablet upright, three
    /// on a phone upright. A phone on its side keeps them in one line anyway, scrolling sideways
    /// where they do not fit, because height is what is short there.
    /// </summary>
    private void ArrangeTools()
    {
        var metrics = Resources!.DisplayMetrics!;
        var config = Resources.Configuration!;
        int width = config.ScreenWidthDp > 0 ? (int)(config.ScreenWidthDp * metrics.Density) : metrics.WidthPixels;
        width -= _root.PaddingLeft + _root.PaddingRight;          // the system's bars at the sides, when there are any
        bool sideways = config.Orientation == Android.Content.Res.Orientation.Landscape
                        && config.SmallestScreenWidthDp < 600;    // a phone on its side; a tablet is laid out by its width
        int unbounded = View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified);

        foreach (var row in _buttonRows) (row.Parent as ViewGroup)?.RemoveView(row);
        _toolRows.RemoveAllViews();
        LinearLayout? line = null;
        int used = 0;
        foreach (var row in _buttonRows)
        {
            row.Measure(unbounded, unbounded);
            if (line is null || (!sideways && used > 0 && used + row.MeasuredWidth > width))
            {
                line = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                line.SetGravity(GravityFlags.CenterVertical);
                _toolRows.AddView(line);
                used = 0;
            }
            line.AddView(row);
            used += row.MeasuredWidth;
        }
    }

    /// <summary>Censor (milestone 4): how to hide the words of what is selected, or put them back.</summary>
    private void ShowCensor()
    {
        var editor = _editor;
        if (editor is null || _busy) return;
        if (editor.SelectedIds.Count == 0) { _ = CensorAsync(editor, CensorKind.Reverse); return; }   // says to tap a clip first
        var items = new List<(string Text, CensorKind Kind)>
        {
            ("Reverse (play it backwards)", CensorKind.Reverse),
            ("Muffle (as if through a wall)", CensorKind.Muffle),
        };
        if (editor.SelectionHasCensored) items.Add(("Put the words back", CensorKind.None));
        int n = editor.SelectedIds.Count;
        new AlertDialog.Builder(this)
            .SetTitle(n == 1 ? "Censor the clip" : $"Censor {n} clips")!
            .SetItems(items.Select(i => i.Text).ToArray(), (_, e) => _ = CensorAsync(editor, items[e.Which].Kind))!
            .Show();
    }

    private async Task CensorAsync(PhoneEditor editor, CensorKind kind)
    {
        _busy = true;
        try { await editor.CensorSelectionAsync(kind); }
        finally { _busy = false; RefreshAll(); }
    }

    public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ArrangeTools();
    }

    private void ShowLibrary()
    {
        _editorScreen.Visibility = ViewStates.Gone;
        _libraryScreen.Visibility = ViewStates.Visible;
        _projectRows.RemoveAllViews();
        foreach (var entry in _library.List())
        {
            var row = new TextView(this);
            row.SetTextColor(Ui.Text);
            row.SetTextSize(ComplexUnitType.Sp, 16);
            row.SetPadding(Ui.DpInt(this, 14), Ui.DpInt(this, 14), Ui.DpInt(this, 14), Ui.DpInt(this, 14));
            row.SetBackgroundColor(Ui.Panel);
            row.Text = $"{entry.Name}\n{entry.Modified:d MMM, HH:mm} · {Ui.Megabytes(entry.Bytes)}";
            row.Clickable = true;
            row.Click += (_, _) => { if (!_busy) _ = OpenProjectAsync(entry.ProjectFile); };
            row.LongClick += (_, _) => ConfirmDelete(entry);
            var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            lp.SetMargins(0, 0, 0, Ui.DpInt(this, 8));
            _projectRows.AddView(row, lp);
        }
        if (_projectRows.ChildCount == 0)
        {
            var none = new TextView(this) { Text = "No projects yet." };
            none.SetTextColor(Ui.Dim);
            _projectRows.AddView(none);
        }
    }

    private void ShowEditor(PhoneEditor editor)
    {
        _editor = editor;
        _wasPlaying = false;
        _snapShown = null;
        _selectShown = null;
        _loopShown = null;
        _play.Text = "▶";
        _play.ContentDescription = "Play";
        editor.Changed += OnEditorChanged;
        _title.Text = editor.Session.Project.Tracks.Count > 0 ? editor.Session.Project.Tracks[0].Name : editor.Session.Project.Name;
        _timeline.Show(editor);
        _libraryScreen.Visibility = ViewStates.Gone;
        _editorScreen.Visibility = ViewStates.Visible;
        _prefs.Edit()!.PutString("open", editor.ProjectPath)!.Apply();
        RefreshAll();
    }

    /// <summary>Saves and lets go of the open project. Nothing is lost by leaving.</summary>
    private void CloseEditor()
    {
        var editor = _editor;
        if (editor is null) return;
        _editor = null;
        editor.Changed -= OnEditorChanged;
        try
        {
            editor.LetGo();
            editor.Pause();
            editor.SaveView(_timeline.Viewport);
            editor.SaveNow();
        }
        catch (Exception ex) { Log.Warn(LogTag, "closing: " + ex.Message); }
        _timeline.Detach();
        _focus?.Release();
        editor.Dispose();
    }

    private void CloseEditorToLibrary()
    {
        if (_busy) return;
        CloseEditor();
        _prefs.Edit()!.Remove("open")!.Apply();
        ShowLibrary();
    }

    private void ConfirmDelete(ProjectLibrary.Entry entry)
    {
        new AlertDialog.Builder(this)
            .SetTitle($"Delete {entry.Name}?")!
            .SetMessage("The project, its versions and the app's copy of the song go. The original song, wherever it came from, is not touched. This cannot be undone.")!
            .SetPositiveButton("Delete", (_, _) => { _library.Delete(entry); ShowLibrary(); })!
            .SetNegativeButton("Keep", (_, _) => { })!
            .Show();
    }

    // ---------------------------------------------------------------- keeping the screen current

    private void OnEditorChanged()
    {
        if (Looper.MyLooper() == Looper.MainLooper) RefreshAll();
        else RunOnUiThread(RefreshAll);
    }

    /// <summary>
    /// Brings the editor screen up to date. It runs four times a second, so it touches a view only
    /// when what it shows has changed: a screen that redraws itself for nothing drains the battery,
    /// and never comes to rest.
    /// </summary>
    private void RefreshAll()
    {
        var editor = _editor;
        if (editor is null) return;
        SetText(_status, editor.Status);
        SetText(_undoHint, editor.UndoLabel is { } label ? $"Undo: {label}" : "");
        SetAlpha(_undo, editor.CanUndo ? 1f : 0.35f);
        SetAlpha(_redo, editor.CanRedo ? 1f : 0.35f);
        if (_snapShown != editor.SnapEnabled) { _snapShown = editor.SnapEnabled; Ui.SetOn(_snap, editor.SnapEnabled); }
        if (_selectShown != editor.SelectMode) { _selectShown = editor.SelectMode; Ui.SetOn(_select, editor.SelectMode); }
        if (_loopShown != editor.LoopMode) { _loopShown = editor.LoopMode; Ui.SetOn(_loop, editor.LoopMode); }
        SetAlpha(_paste, editor.HasClipboard ? 1f : 0.35f);
        bool playing = editor.IsPlaying;
        if (playing != _wasPlaying)
        {
            _wasPlaying = playing;
            _play.Text = playing ? "❚❚" : "▶";
            _play.ContentDescription = playing ? "Pause" : "Play";
            _timeline.KeepScreenOn = playing;
            if (playing) _focus?.Request(); else _focus?.Release();
        }
        RefreshClock();
        Trace();
    }

    private bool? _snapShown, _selectShown, _loopShown;

    private static void SetText(TextView view, string text)
    {
        if (view.Text != text) view.Text = text;
    }

    private static void SetAlpha(View view, float alpha)
    {
        if (view.Alpha != alpha) view.Alpha = alpha;
    }

    private void RefreshClock()
    {
        if (_editor is { } editor) SetText(_clock, Ui.Clock(editor.PlayheadSeconds, _timeline.Viewport.PixelsPerSecond > 400 ? 2 : 1));
    }

    /// <summary>Four times a second: save if it is time to, stop at the end of the song, keep the buttons honest.</summary>
    private void Tick()
    {
        try
        {
            var editor = _editor;
            if (editor is not null && !_busy)
            {
                editor.AutosaveIfDue();
                if (editor.IsPlaying && editor.PlayheadSeconds > editor.LengthSeconds + 0.25)
                {
                    editor.Pause();
                    editor.SeekTo(editor.LengthSeconds);
                }
                RefreshAll();
            }
        }
        catch (Exception ex) { Log.Warn(LogTag, "tick: " + ex.Message); }
        _handler.PostDelayed(Tick, 250);
    }

    private void ToggleSnap()
    {
        if (_editor is null) return;
        _editor.SnapEnabled = !_editor.SnapEnabled;
        RefreshAll();
    }

    private void ToggleSelect()
    {
        if (_editor is null || _busy) return;
        _editor.SelectMode = !_editor.SelectMode;
        RefreshAll();
    }

    private void ToggleLoop()
    {
        if (_editor is null || _busy) return;
        _editor.LoopMode = !_editor.LoopMode;
        RefreshAll();
    }

    private void ShowMenu()
    {
        var editor = _editor;
        if (editor is null || _busy) return;
        var items = new List<(string Text, Action Do)>
        {
            ("Export…", Export),
        };
        if (HaveExport) items.Add(($"Send the export again ({_exportedName})", OfferExport));
        items.Add((editor.LimiterEnabled ? "Limiter: on (tap to turn off)" : "Limiter: off (tap to turn on)",
                   () => editor.LimiterEnabled = !editor.LimiterEnabled));
        items.Add(("Self-check", RunSelfCheck));
        items.Add(("About", ShowAbout));
        new AlertDialog.Builder(this)
            .SetItems(items.Select(i => i.Text).ToArray(), (_, e) => items[e.Which].Do())!
            .Show();
    }

    private void ShowAbout()
    {
        new AlertDialog.Builder(this)
            .SetTitle("Benchmix " + VersionName())!
            .SetMessage("A cut-and-splice editor for one song at a time.\n\n"
                      + "It asks Android for no permissions and cannot use the network. A song you open is copied into the app; "
                      + "the original is only read. Exports are new files.\n\n"
                      + "Sound files are read and written with NAudio (MIT licence).\n\n"
                      + $"MP3 files are made with LAME {Lame.Version() ?? "3.100"} (lame.sourceforge.io), under the GNU Library General Public "
                      + "License, version 2 or later. It is in the app unchanged, as a library of its own; its source is at that address.")!
            .SetPositiveButton("Close", (_, _) => { })!
            .Show();
    }

    /// <summary>The version as a person reads it: "1.1.0 beta" for the package's 1.1.0-beta.</summary>
    private string VersionName()
    {
        try { return (PackageManager!.GetPackageInfo(PackageName!, PackageManager.PackageInfoFlags.Of(0L))!.VersionName ?? "?").Replace("-beta", " beta"); }
        catch { return "?"; }
    }

    /// <summary>A box that says what is going on while something long runs. It cannot be dismissed by a tap.</summary>
    private (AlertDialog Dialog, ProgressBar Bar, TextView Text) ShowBusy(string message)
    {
        _busy = true;
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        int pad = Ui.DpInt(this, 20);
        box.SetPadding(pad, pad, pad, pad);
        var text = new TextView(this) { Text = message };
        text.SetTextColor(Ui.Text);
        text.SetTextSize(ComplexUnitType.Sp, 15);
        box.AddView(text);
        var bar = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000, Indeterminate = true };
        box.AddView(bar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        var dialog = new AlertDialog.Builder(this).SetView(box)!.SetCancelable(false)!.Create()!;
        dialog.Show();
        return (dialog, bar, text);
    }

    private void EndBusy(AlertDialog dialog)
    {
        _busy = false;
        try { dialog.Dismiss(); } catch { }
    }

    private void Alert(string title, string message)
    {
        Log.Info(LogTag, $"alert: {title}: {message}");
        new AlertDialog.Builder(this).SetTitle(title)!.SetMessage(message)!.SetPositiveButton("OK", (_, _) => { })!.Show();
    }

    // ---------------------------------------------------------------- the app's life

    protected override void OnResume()
    {
        base.OnResume();
        _noisy = new NoisyReceiver(() => _editor?.Pause());
        RegisterReceiver(_noisy, new IntentFilter(AudioManager.ActionAudioBecomingNoisy), ReceiverFlags.NotExported);
    }

    /// <summary>Leaving the app, for any reason: playback stops and the project is written now, not in two seconds.</summary>
    protected override void OnPause()
    {
        base.OnPause();
        if (_noisy is not null) { try { UnregisterReceiver(_noisy); } catch { } _noisy = null; }
        var editor = _editor;
        if (editor is null) return;
        try
        {
            editor.LetGo();
            editor.Pause();
            editor.SaveView(_timeline.Viewport);
            if (editor.Dirty) editor.SaveNow();
        }
        catch (Exception ex) { Log.Warn(LogTag, "pausing: " + ex.Message); }
    }

    protected override void OnDestroy()
    {
        _handler.RemoveCallbacksAndMessages(null);
        CloseEditor();
        base.OnDestroy();
    }

#pragma warning disable CS0672, CS0618, CA1422    // the manifest keeps the classic Back, so this is still what Android calls
    public override void OnBackPressed()
    {
        if (_busy) return;
        if (_editor is not null) CloseEditorToLibrary();
        else base.OnBackPressed();
    }
#pragma warning restore CS0672, CS0618, CA1422

    /// <summary>Everything a script driving the hidden test phone needs to know where to touch and what happened.</summary>
    private void Trace()
    {
        if (!_trace || _editor is not { } editor) return;
        var clips = new List<string>();
        for (int t = 0; t < editor.TrackCount; t++)
            foreach (var c in editor.ClipsOn(t))
                clips.Add(System.FormattableString.Invariant($"{t}:{c.StartSeconds:0.#####}-{c.EndSeconds:0.#####}{(c.Selected ? "*" : "")}{(c.CrossfadeSeconds > 0 ? "x" : "")}{(c.Censor == CensorKind.Reverse ? "r" : c.Censor == CensorKind.Muffle ? "m" : "")}"));
        var tracks = Enumerable.Range(0, editor.TrackCount).Select(t => editor.TrackInfo(t))
                               .Select(t => $"{t.Index}:{(t.Muted ? "M" : "")}{(t.Soloed ? "S" : "")}{(t.Heard ? "" : "-")}");
        var modes = new List<string>();
        if (editor.SelectMode) modes.Add("select");
        if (editor.LoopMode) modes.Add("loop");
        if (editor.SnapEnabled) modes.Add("snap");
        if (editor.HasClipboard) modes.Add("clipboard");
        string line = System.FormattableString.Invariant(
            $"trace {_timeline.Describe()} playhead={editor.Session.Engine.PositionSeconds:0.#####} playing={editor.IsPlaying} dirty={editor.Dirty} undo={editor.UndoLabel ?? "-"} tracks=[{string.Join(" ", tracks)}] clips=[{string.Join(" ", clips)}] active={editor.ActiveTrack} modes={(modes.Count == 0 ? "-" : string.Join(",", modes))} underruns={editor.Output?.Underruns ?? 0} status={editor.Status}");
        if (line == _lastTrace) return;
        _lastTrace = line;
        Log.Info(LogTag, line);
    }

    private sealed class InsetPadding : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
            v.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
            return insets;
        }
    }

    /// <summary>Headphones pulled out: the song must not carry on out of the speaker.</summary>
    private sealed class NoisyReceiver(Action pause) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => pause();
    }
}

/// <summary>
/// Android's audio focus: asked for when the song plays, given back when it stops, and a pause
/// when something else takes it — a call, another player.
/// </summary>
internal sealed class PlaybackFocus : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
{
    private readonly AudioManager? _manager;
    private readonly Action _lost;
    private AudioFocusRequestClass? _request;

    public PlaybackFocus(Context context, Action lost)
    {
        _manager = (AudioManager?)context.GetSystemService(Context.AudioService);
        _lost = lost;
    }

    public void Request()
    {
        if (_manager is null || _request is not null) return;
        var attributes = new AudioAttributes.Builder()!.SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Music)!.Build()!;
        _request = new AudioFocusRequestClass.Builder(Android.Media.AudioFocus.Gain)!
            .SetAudioAttributes(attributes)!
            .SetOnAudioFocusChangeListener(this)!
            .Build();
        if (_manager.RequestAudioFocus(_request!) != AudioFocusRequest.Granted)
        {
            _request = null;
            _lost();
        }
    }

    public void Release()
    {
        if (_manager is null || _request is null) return;
        try { _manager.AbandonAudioFocusRequest(_request); } catch { }
        _request = null;
    }

    public void OnAudioFocusChange(Android.Media.AudioFocus focusChange)
    {
        if (focusChange is Android.Media.AudioFocus.Loss or Android.Media.AudioFocus.LossTransient or Android.Media.AudioFocus.LossTransientCanDuck)
        {
            _request = null;
            _lost();
        }
    }
}
