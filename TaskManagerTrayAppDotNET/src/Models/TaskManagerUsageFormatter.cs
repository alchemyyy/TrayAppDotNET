using System.Globalization;

namespace TaskManagerTrayAppDotNET.Models;

/// <summary>Formats resource values shared by App History and Users rows.</summary>
/// <remarks>
/// Each numeric formatter returns <c>previous</c> when it holds the same text, so refreshed rows keep their
/// strings while the displayed value is unchanged.
/// </remarks>
internal static class TaskManagerUsageFormatter
{
    private const double BytesPerMebibyte = 1_048_576;
    private const double BytesPerMegabit = 1_000_000.0 / 8;
    private const int MaximumStackFormattedLength = 128;

    public static string FormatCPUTime(long ticks) => ProcessLifetime.Format(Math.Max(val1: 0, ticks));

    public static string FormatAppHistoryNetwork(
        double bytes,
        CultureInfo? culture = null,
        string? previous = null)
    {
        if (!double.IsFinite(bytes) || bytes < 0) return UnavailableText;

        return FormatNumber(bytes / BytesPerMebibyte, format: "0.#", suffix: " MB", culture, previous);
    }

    public static string FormatCPUPercent(
        double percent,
        CultureInfo? culture = null,
        string? previous = null)
    {
        if (!double.IsFinite(percent) || percent < 0) return UnavailableText;

        return FormatNumber(percent, format: "0.#", suffix: "%", culture, previous);
    }

    public static string FormatMemory(
        long bytes,
        CultureInfo? culture = null,
        string? previous = null)
    {
        if (bytes < 0) return UnavailableText;

        return FormatNumber(bytes / BytesPerMebibyte, format: "N1", suffix: " MB", culture, previous);
    }

    public static string FormatDiskRate(
        bool isAvailable,
        double bytesPerSecond,
        CultureInfo? culture = null,
        string? previous = null)
    {
        if (!isAvailable || !double.IsFinite(bytesPerSecond) || bytesPerSecond < 0)
            return UnavailableText;

        return FormatNumber(bytesPerSecond / BytesPerMebibyte, format: "0.#", suffix: " MB/s", culture, previous);
    }

    public static string FormatNetworkRate(
        bool isAvailable,
        double bytesPerSecond,
        CultureInfo? culture = null,
        string? previous = null)
    {
        if (!isAvailable || !double.IsFinite(bytesPerSecond) || bytesPerSecond < 0)
            return UnavailableText;

        return FormatNumber(bytesPerSecond / BytesPerMegabit, format: "0.#", suffix: " Mbps", culture, previous);
    }

    public static string FormatSessionState(UserSessionState state) => state switch
    {
        UserSessionState.Active => LocalizationManager.Instance[nameof(AppStrings.Users_SessionState_Active)],
        UserSessionState.Connected => LocalizationManager.Instance[nameof(AppStrings.Users_SessionState_Connected)],
        UserSessionState.Disconnected => LocalizationManager.Instance[nameof(AppStrings.Users_SessionState_Disconnected)],
        UserSessionState.Idle => LocalizationManager.Instance[nameof(AppStrings.Users_SessionState_Idle)],
        _ => string.Empty
    };

    /// <summary>Returns <paramref name="previous"/> when it equals <paramref name="text"/>, otherwise a new string.</summary>
    public static string ReuseOrCreate(ReadOnlySpan<char> text, string? previous) =>
        previous != null && text.SequenceEqual(previous) ? previous : new string(text);

    private static string FormatNumber(
        double value,
        string format,
        string suffix,
        CultureInfo? culture,
        string? previous)
    {
        CultureInfo effectiveCulture = culture ?? CultureInfo.CurrentCulture;
        Span<char> buffer = stackalloc char[MaximumStackFormattedLength];
        if (!value.TryFormat(buffer, out int written, format, effectiveCulture)
            || written + suffix.Length > buffer.Length)
            return string.Concat(value.ToString(format, effectiveCulture), suffix);

        suffix.CopyTo(buffer[written..]);
        return ReuseOrCreate(buffer[..(written + suffix.Length)], previous);
    }

    private static string UnavailableText => LocalizationManager.Instance[nameof(CommonStrings.Common_Unavailable)];
}
