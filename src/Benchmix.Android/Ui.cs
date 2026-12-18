using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Util;
using Android.Views;
using Android.Widget;

namespace Benchmix.Phone;

/// <summary>The app's few colours and the way its plain buttons are made. The dark look of the desktop.</summary>
internal static class Ui
{
    public static readonly Color Background = Color.ParseColor("#14161A");
    public static readonly Color Panel = Color.ParseColor("#1C1F26");
    public static readonly Color Lane = Color.ParseColor("#191C22");
    public static readonly Color ClipFill = Color.ParseColor("#232936");
    public static readonly Color ClipEdge = Color.ParseColor("#3A4254");
    public static readonly Color Wave = Color.ParseColor("#3E7BFA");
    public static readonly Color WaveMuted = Color.ParseColor("#4A5266");
    public static readonly Color Selected = Color.ParseColor("#FFFFFF");
    public static readonly Color Playhead = Color.ParseColor("#F5C518");
    public static readonly Color Snap = Color.ParseColor("#12A594");
    public static readonly Color Loop = Color.ParseColor("#46A758");
    public static readonly Color Censor = Color.ParseColor("#E5484D");
    public static readonly Color Text = Color.ParseColor("#E6E9EF");
    public static readonly Color Dim = Color.ParseColor("#8B94A5");
    public static readonly Color Button = Color.ParseColor("#2A2F3A");
    public static readonly Color ButtonOn = Color.ParseColor("#3E7BFA");
    public static readonly Color Danger = Color.ParseColor("#E5484D");
    public static readonly Color MuteOn = Color.ParseColor("#F76B15");
    public static readonly Color SoloOn = Color.ParseColor("#30A46C");
    public static readonly Color LaneSilent = Color.ParseColor("#15171C");
    public static readonly Color Window = Color.Argb(60, 255, 255, 255);

    public static float Dp(Context context, float dp)
        => TypedValue.ApplyDimension(ComplexUnitType.Dip, dp, context.Resources!.DisplayMetrics);

    public static int DpInt(Context context, float dp) => (int)Math.Round(Dp(context, dp));

    /// <summary>A plain rounded button, big enough for a thumb (48 dp tall).</summary>
    public static Button MakeButton(Context context, string text, Action onClick, string? description = null)
    {
        var button = new Button(context) { Text = text };
        button.SetAllCaps(false);
        button.SetTextColor(Text);
        button.SetTextSize(ComplexUnitType.Sp, 15);
        button.SetMinHeight(DpInt(context, 48));
        button.SetMinimumHeight(DpInt(context, 48));
        button.SetMinWidth(DpInt(context, 52));
        button.SetMinimumWidth(DpInt(context, 52));
        button.SetPadding(DpInt(context, 14), 0, DpInt(context, 14), 0);
        button.StateListAnimator = null;
        button.ContentDescription = description ?? text;
        SetOn(button, false);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>Draws a button lit (a mode that is on) or plain.</summary>
    public static void SetOn(Button button, bool on)
    {
        var shape = new GradientDrawable();
        shape.SetColor(on ? ButtonOn : Button);
        shape.SetCornerRadius(Dp(button.Context!, 10));
        button.Background = shape;
    }

    public static LinearLayout.LayoutParams Spaced(Context context, int width = ViewGroup.LayoutParams.WrapContent, float weight = 0)
    {
        var lp = new LinearLayout.LayoutParams(width, ViewGroup.LayoutParams.WrapContent, weight);
        int gap = DpInt(context, 4);
        lp.SetMargins(gap, gap, gap, gap);
        return lp;
    }

    /// <summary>1:23.4, or 0:05.25 when zoomed in far enough to need hundredths.</summary>
    public static string Clock(double seconds, int decimals = 1)
    {
        if (seconds < 0) seconds = 0;
        // Rounded to what is shown first, then split: 239.7 s is 4:00, not "3:60".
        double scale = Math.Pow(10, Math.Max(0, decimals));
        seconds = Math.Round(seconds * scale, MidpointRounding.AwayFromZero) / scale;
        int minutes = (int)(seconds / 60);
        double rest = Math.Max(0, seconds - minutes * 60);
        string format = decimals <= 0 ? "00" : "00." + new string('0', decimals);
        return $"{minutes}:{rest.ToString(format, System.Globalization.CultureInfo.InvariantCulture)}";
    }

    public static string Megabytes(long bytes) => $"{bytes / 1048576.0:0.#} MB";
}
