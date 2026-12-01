using System.Globalization;
using System.Net;
using System.Xml;
using DeviceControl.Hunting;

namespace DeviceControl.Desktop.Hunting;

internal static class HuntingQueries
{
    internal static HuntingQuery Parse(string query, string interval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        interval = interval.Trim();
        if (interval.Length == 0)
            return new(query);

        var dates = interval.Split('/');
        if (dates.Length == 2 && TryTimestamp(dates[0], out var start) && TryTimestamp(dates[1], out var end))
            return HuntingQuery.ForInterval(query, start, end);

        // Preserve the requested ISO duration verbatim. XmlConvert approximates months and years.
        if (dates.Length == 1 && interval.StartsWith('P') && XmlConvert.ToTimeSpan(interval) > TimeSpan.Zero)
            return new(query, interval);
        throw new FormatException("Enter a positive ISO 8601 duration or an ISO start/end interval with offsets.");
    }

    private static bool TryTimestamp(string text, out DateTimeOffset value)
    {
        string[] formats = ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];
        value = default;
        return (text.EndsWith('Z') || (text.Length > 16 && text[^6] is '+' or '-')) &&
            DateTimeOffset.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    internal static GraphHuntingClient Fixtures() => new(new FixtureHuntingTransport([
        (HuntingPresets.Discovery, Load("discovery")),
        (HuntingPresets.PolicyImpact, Load("policy-impact"))
    ]));

    private static HuntingResponse Load(string name)
    {
        var resource = $"DeviceControl.Desktop.Hunting.Fixtures.{name}.json";
        using var stream = typeof(HuntingQueries).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException("The embedded hunting fixture is unavailable.");
        using var reader = new StreamReader(stream);
        return new(HttpStatusCode.OK, reader.ReadToEnd(), $"Embedded {name} fixture");
    }
}
