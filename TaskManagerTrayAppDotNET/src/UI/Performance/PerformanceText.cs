using System.Globalization;
using System.Text;

namespace TaskManagerTrayAppDotNET.UI.Performance;

/// <summary>Resource lookups shared by the Performance page views.</summary>
internal static class PerformanceText
{
    [ThreadStatic] private static StringBuilder? t_textBuilder;

    /// <summary>The placeholder shown for a value Windows did not report.</summary>
    internal static string Unavailable => L(nameof(AppStrings.Perf_Unavailable));

    internal static string L(string key) => LocalizationManager.Instance[key];

    internal static string F(string key, params object[] arguments) =>
        string.Format(CultureInfo.CurrentCulture, L(key), arguments);

    /// <summary>Returns the parsed resource format for <paramref name="key"/>, parsing again only after it changes.</summary>
    internal static CompositeFormat GetFormat(ref CompositeFormat? cached, string key)
    {
        string format = L(key);
        if (cached == null || !string.Equals(cached.Format, format, StringComparison.Ordinal))
            cached = CompositeFormat.Parse(format);
        return cached;
    }

    /// <summary>
    /// Returns this thread's emptied text builder. The caller finishes its text before formatting anything else that
    /// rents it.
    /// </summary>
    internal static StringBuilder RentTextBuilder() => (t_textBuilder ??= new StringBuilder()).Clear();

    /// <summary>Returns <paramref name="previous"/> while it holds the built text, so unchanged text keeps its string.</summary>
    internal static string ToText(StringBuilder builder, string? previous) =>
        previous != null && builder.Equals(previous.AsSpan()) ? previous : builder.ToString();
}
