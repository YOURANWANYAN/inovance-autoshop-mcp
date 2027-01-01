namespace InovanceAutoshop.Worker;

// Wall-clock budget for a single capture_ladder scroll operation. Each WM_VSCROLL step in the
// scroll loop sleeps and reads the scrollbar position back, so a pathological ladder view
// (e.g. a modal dialog swallowing messages) could keep the bounded-iteration loop alive for
// minutes. The deadline bounds the whole loop; reaching it leaves the view at the last settled
// position and is reported as a warning instead of failing the capture.
// Configure with AUTOSHOP_CAPTURE_SCROLL_DEADLINE_MS (positive integer milliseconds); an unset,
// invalid or non-positive value falls back to the default.
public static class CaptureScrollDeadline
{
    public const string EnvVar = "AUTOSHOP_CAPTURE_SCROLL_DEADLINE_MS";
    public const int DefaultMs = 120_000;

    // raw is for tests; production callers pass null to read the environment variable.
    public static int ResolveMs(string? raw = null)
    {
        if (raw is null) raw = Environment.GetEnvironmentVariable(EnvVar);
        return raw is not null
            && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int ms)
            && ms > 0
            ? ms
            : DefaultMs;
    }
}
