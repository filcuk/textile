using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

/// <summary>Checks the configuration of a schedule and works out when it is due.</summary>
public sealed class ScheduleTimes
{
    private const int MaxTimes = 100;
    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ss";
    private static readonly string[] WeekIndexes = ["First", "Second", "Third", "Fourth", "Fifth"];
    private static readonly FrozenDictionary<string, string> Zones = LoadZones();

    private readonly TimeZoneInfo _zone;
    private readonly DateTime _localStart;
    private readonly DateTimeOffset _end;
    private readonly TimeSpan _interval;
    private readonly TimeSpan[] _times = [];
    private readonly Func<DateTime, bool> _runsOn = _ => true;

    public ScheduleTimes(JsonElement configuration)
    {
        if (configuration.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("configuration is required");
        }

        var type = DefinitionRules.Text(configuration, "type");
        _localStart = ReadDate(configuration, "startDateTime");
        var localEnd = ReadDate(configuration, "endDateTime");
        if (localEnd <= _localStart)
        {
            throw Invalid("endDateTime must be later than startDateTime");
        }

        _zone = ReadZone(DefinitionRules.Text(configuration, "localTimeZoneId"));
        Start = ToUtc(_localStart);
        _end = ToUtc(localEnd);
        Json = Write(json =>
        {
            json.WriteString("startDateTime", _localStart.ToString(TimeFormat, CultureInfo.InvariantCulture));
            json.WriteString("endDateTime", localEnd.ToString(TimeFormat, CultureInfo.InvariantCulture));
            json.WriteString("localTimeZoneId", DefinitionRules.Text(configuration, "localTimeZoneId"));
            json.WriteString("type", type);
            foreach (var name in type switch
            {
                "Cron" => ["interval"],
                "Daily" => ["times"],
                "Weekly" => ["times", "weekdays"],
                "Monthly" => ["recurrence", "occurrence", "times"],
                _ => Array.Empty<string>(),
            })
            {
                if (configuration.TryGetProperty(name, out var value))
                {
                    json.WritePropertyName(name);
                    value.WriteTo(json);
                }
            }
        });

        switch (type)
        {
            case "Cron":
                _interval = TimeSpan.FromMinutes(ReadNumber(configuration, "interval", 5_270_400));
                return;
            case "Daily":
                break;
            case "Weekly":
                var days = ReadList(configuration, "weekdays", 7).Select(ReadWeekday).ToHashSet();
                _runsOn = date => days.Contains(date.DayOfWeek);
                break;
            case "Monthly":
                var months = ReadNumber(configuration, "recurrence", 12);
                var occurs = ReadOccurrence(DefinitionRules.Property(configuration, "occurrence"));
                _runsOn = date => (((date.Year - _localStart.Year) * 12) + date.Month - _localStart.Month) % months == 0 && occurs(date);
                break;
            default:
                throw Invalid("type must be Cron, Daily, Weekly or Monthly");
        }

        _times = [.. ReadList(configuration, "times", MaxTimes).Select(ReadTime).Distinct().OrderDescending()];
    }

    public DateTimeOffset Start { get; }

    /// <summary>The configuration without anything textile does not know.</summary>
    public string Json { get; }

    /// <summary>Whether a new schedule starts a job at once, which a past start time does.</summary>
    public bool StartsAtOnce(DateTimeOffset now) => Start <= now && now < _end;

    /// <summary>The due times after one moment and up to another, latest first.</summary>
    public IEnumerable<DateTimeOffset> Between(DateTimeOffset after, DateTimeOffset until)
    {
        until = until < _end ? until : _end;
        if (until < Start || until <= after)
        {
            yield break;
        }

        if (_times.Length == 0)
        {
            for (var count = (until - Start).Ticks / _interval.Ticks; count >= 0; count--)
            {
                var due = Start.AddTicks(count * _interval.Ticks);
                if (due <= after)
                {
                    yield break;
                }

                yield return due;
            }

            yield break;
        }

        var first = ToLocal(after > Start ? after : Start).Date;
        for (var date = ToLocal(until).Date; date >= first; date = date.AddDays(-1))
        {
            if (!_runsOn(date))
            {
                continue;
            }

            foreach (var due in _times.Select(time => ToUtc(date + time)))
            {
                if (due > after && due >= Start && due <= until)
                {
                    yield return due;
                }
            }
        }
    }

    private DateTime ToLocal(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, _zone).DateTime;

    private DateTimeOffset ToUtc(DateTime local)
    {
        // Times skipped when clocks go forward run an hour later.
        local = _zone.IsInvalidTime(local) ? local.AddHours(1) : local;
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, _zone));
    }

    private static DateTime ReadDate(JsonElement configuration, string name)
    {
        if (!DateTimeOffset.TryParse(
            DefinitionRules.Text(configuration, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
        {
            throw Invalid($"{name} must be a date and time like 2024-04-28T00:00:00");
        }

        // The zone always comes from localTimeZoneId, but an offset shifts the clock time first.
        return DateTime.SpecifyKind(time.UtcDateTime, DateTimeKind.Unspecified);
    }

    private static TimeZoneInfo ReadZone(string? name)
    {
        if (name is null || !Zones.TryGetValue(name, out var iana))
        {
            throw Invalid("localTimeZoneId must be a Windows time zone name, such as 'Central Standard Time'");
        }

        return TimeZoneInfo.TryFindSystemTimeZoneById(OperatingSystem.IsWindows() ? name : iana, out var zone)
            ? zone
            : throw ApiException.NotEmulated($"the time zone '{name}', which this computer does not know");
    }

    private static int ReadNumber(JsonElement parent, string name, int max) =>
        DefinitionRules.Property(parent, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetInt32(out var number) && number >= 1 && number <= max
            ? number
            : throw Invalid($"{name} must be a whole number from 1 to {max}");

    private static IEnumerable<string?> ReadList(JsonElement parent, string name, int max) =>
        DefinitionRules.Property(parent, name) is { ValueKind: JsonValueKind.Array } list
            && list.GetArrayLength() is var length && length >= 1 && length <= max
            ? list.EnumerateArray().Select(entry => entry.ValueKind == JsonValueKind.String ? entry.GetString() : null)
            : throw Invalid($"{name} must be a list of 1 to {max} values");

    private static TimeSpan ReadTime(string? value) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToTimeSpan()
            : throw Invalid($"'{value}' is not a time in the form hh:mm");

    private static DayOfWeek ReadWeekday(string? value) =>
        Enum.GetValues<DayOfWeek>().Cast<DayOfWeek?>().FirstOrDefault(day => day.ToString() == value)
            ?? throw Invalid($"'{value}' is not a day of the week");

    private static Func<DateTime, bool> ReadOccurrence(JsonElement occurrence)
    {
        switch (DefinitionRules.Text(occurrence, "occurrenceType"))
        {
            case "DayOfMonth":
                var day = ReadNumber(occurrence, "dayOfMonth", 31);
                return date => date.Day == day;
            case "OrdinalWeekday":
                var week = Array.IndexOf(WeekIndexes, DefinitionRules.Text(occurrence, "weekIndex"));
                var weekday = ReadWeekday(DefinitionRules.Text(occurrence, "weekday"));
                return week >= 0
                    ? date => date.DayOfWeek == weekday && (date.Day - 1) / 7 == week
                    : throw Invalid("weekIndex must be First, Second, Third, Fourth or Fifth");
            default:
                throw Invalid("occurrenceType must be DayOfMonth or OrdinalWeekday");
        }
    }

    private static string Write(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            write(json);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // .NET can translate these names itself, but not in builds that leave out culture data.
    private static FrozenDictionary<string, string> LoadZones()
    {
        using var reader = new StreamReader(typeof(ScheduleTimes).Assembly.GetManifestResourceStream("WindowsTimeZones.txt")!);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0 && line[0] != '#')
            .Select(line => line.Split('='))
            .ToFrozenDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase);
    }

    private static ApiException Invalid(string reason) =>
        ApiException.BadRequest("InvalidRequest", $"The schedule is not valid: {reason}.");
}
