using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ResetWatch
{
    // America/Los_Angeles on Windows. Resolve against the original post, never check time.
    internal static class Pacific
    {
        static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const string Week = @"\b(?<next>next\s+)?(?<dow>sun(?:day)?|mon(?:day)?|tue(?:s(?:day)?)?|wed(?:nesday)?|thu(?:rs(?:day)?)?|fri(?:day)?|sat(?:urday)?)\b";
        const string Relative = @"\b(?:day after tomorrow|tomorrow|today|tonight|this (?:morning|afternoon|evening))\b";
        const string Clock = @"(?<![\w:.])(?:(?<noon>noon)|(?<mid>midnight|eod|end of (?:the )?day)|(?<h>0?[1-9]|1[0-2])(?::(?<m>[0-5][0-9]))?\s*(?<ap>[ap])\.?m\.?|(?<h>[01]?[0-9]|2[0-3]):(?<m>[0-5][0-9])(?::(?<s>[0-5][0-9]))?)(?![\w:])";
        const string Delay = @"\b(?<mode>within|over|in)\s+(?<next>(?:the\s+)?next\s+)?(?:(?<n>[0-9]{1,4}|an?|one|two|three|four|five|six|twelve)\s+)?(?<unit>hours?|hrs?|minutes?|mins?)\b";
        const string Calendar = @"\b(?:[0-9]{4}-[0-9]{2}-[0-9]{2}|(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:tember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?) +[0-9]{1,2}(?:st|nd|rd|th)?(?:,? +[0-9]{4})?)\b";

        public static void Resolve(DateTimeOffset published, string text, string targetDay,
            DateTimeOffset? expected, out DateTimeOffset? start, out DateTimeOffset? end, out string kind)
        {
            start = end = null;
            kind = "unknown";
            if (text == null) text = "";
            if (text.Length > 4096) text = text.Substring(0, 4096);
            text = Regex.Replace(text.ToLowerInvariant(), @"https?://\S+|\b[0-9]{4}-[0-9][0-9]-[0-9][0-9]t[0-9][0-9]:[0-9][0-9]:[0-9][0-9]\S*", " ");
            text = Regex.Replace(text, @"\s+", " ").Trim();
            bool hasPost = published.Year >= 2000 && published.Year < 9998;
            DateTime publishedDay = TimeZoneInfo.ConvertTime(published, Zone).Date;
            DateTime day;
            bool hasDay = DateTime.TryParseExact(targetDay, "yyyy-MM-dd", Inv, DateTimeStyles.None, out day);
            MatchCollection relative = Regex.Matches(text, Relative);
            MatchCollection week = Regex.Matches(text, Week);
            MatchCollection dates = Regex.Matches(text, Calendar);
            MatchCollection clocks = Regex.Matches(text, Clock);
            MatchCollection delays = Regex.Matches(text, Delay);
            int dayHints = relative.Count + week.Count + dates.Count;
            bool deadline = Regex.IsMatch(text, @"\b(by|before|no later than|until|deadline|eod|end of (?:the )?day)\b");
            bool approx = Regex.IsMatch(text, @"\b(around|about|roughly|approximately|approx|circa)\b|~");
            string label = deadline ? "by" : approx ? "around" : "exact";
            // A structured timestamp can be UTC midnight on a different calendar
            // day. Preserve it for a stated clock, but never invent a clock for "Tuesday".
            if (expected.HasValue)
            {
                DateTimeOffset supplied = expected.Value;
                if (clocks.Count != 0 || delays.Count != 0 ||
                    (dayHints == 0 && (!hasDay || supplied.TimeOfDay != TimeSpan.Zero)))
                {
                    if (delays.Count == 1) label = DelayLabel(delays[0], approx);
                    end = supplied;
                    kind = label;
                    return;
                }
                if (!hasDay)
                {
                    day = supplied.TimeOfDay == TimeSpan.Zero ? supplied.Date : TimeZoneInfo.ConvertTime(supplied, Zone).Date;
                    hasDay = true;
                }
            }
            if (dayHints > 1 && !hasDay) return;
            if (dayHints == 1)
            {
                if (relative.Count == 1 && hasPost)
                {
                    string hint = relative[0].Value;
                    day = publishedDay.AddDays(hint == "tomorrow" ? 1 : hint == "day after tomorrow" ? 2 : 0);
                    hasDay = true;
                }
                else if (week.Count == 1 && hasPost)
                {
                    Match wd = week[0];
                    int dow = "sunmontuewedthufrisat".IndexOf(wd.Groups["dow"].Value.Substring(0, 3), StringComparison.Ordinal) / 3;
                    int add = (dow - (int)publishedDay.DayOfWeek + 7) % 7;
                    if (add == 0 && wd.Groups["next"].Success) add = 7;
                    day = publishedDay.AddDays(add);
                    hasDay = true;
                }
                else if (dates.Count == 1 && !hasDay)
                {
                    string iso = Regex.Replace(dates[0].Value, @"(?<=[0-9])(?:st|nd|rd|th)\b|,", "");
                    bool withYear = Regex.IsMatch(iso, @"\b[0-9]{4}\b");
                    if (!withYear && !hasPost) return;
                    if (!withYear) iso += " " + publishedDay.Year.ToString(Inv);
                    if (!DateTime.TryParseExact(iso, new[] { "yyyy-MM-dd", "MMM d yyyy", "MMMM d yyyy" }, Inv, DateTimeStyles.None, out day)) return;
                    if (!withYear && day < publishedDay)
                    {
                        if (publishedDay.Month != 12 || day.Month != 1) return;
                        day = day.AddYears(1);
                    }
                    hasDay = true;
                }
            }
            if (delays.Count != 0)
            {
                if (!hasPost || clocks.Count != 0 || delays.Count > 1 || dayHints != 0) return;
                Match delay = delays[0];
                string raw = delay.Groups["n"].Value;
                int amount;
                if (!Int32.TryParse(raw, out amount))
                {
                    if (raw == "" && (!delay.Groups["next"].Success || delay.Groups["unit"].Value.EndsWith("s", StringComparison.Ordinal))) return;
                    amount = raw == "twelve" ? 12 : Array.IndexOf(new[] { "", "one", "two", "three", "four", "five", "six" }, raw);
                    if (amount < 1) amount = 1;
                }
                int minutes = amount * (delay.Groups["unit"].Value[0] == 'h' ? 60 : 1);
                if (minutes < 1 || minutes > 7 * 1440) return;
                end = published.AddMinutes(minutes);
                kind = DelayLabel(delay, approx);
                return;
            }
            if (clocks.Count > 1 || day.Year >= 9999 || (hasDay && day.Year < 2000)) return;
            if (Regex.IsMatch(text, @"\b[0-9]{1,2}\s*(?:-|–|to)\s*[0-9]{1,2}\s*(?:[ap]\.?m|:)")) return;
            if (Regex.IsMatch(text, @"\b(not before|no earlier than|after|from|between)\s+(?:about\s+)?(?:[0-9]|noon|midnight)")) return;
            if (clocks.Count == 1)
            {
                Match clock = clocks[0];
                bool midnight = clock.Groups["mid"].Success;
                if (!hasDay)
                {
                    if (!hasPost || dayHints > 0) return;
                    day = publishedDay;
                }
                if (Regex.IsMatch(text, @"\b(utc|gmt|cet|cest|bst|jst|ist|[ecm][sd]?t)\b")) return;
                int hour = Number(clock, "h");
                if (clock.Groups["ap"].Success) hour = hour % 12 + (clock.Groups["ap"].Value == "p" ? 12 : 0);
                if (clock.Groups["noon"].Success) hour = 12;
                if (midnight && (deadline || !hasDay || Regex.IsMatch(text, @"\b(today|tonight)\b"))) hour = 24;
                DateTime local = day.AddHours(hour).AddMinutes(Number(clock, "m")).AddSeconds(Number(clock, "s"));
                if (Zone.IsInvalidTime(local) || Zone.IsAmbiguousTime(local)) return;
                DateTimeOffset instant = AsPacific(local);
                if (!hasDay && instant < published) return;
                end = instant;
                kind = label;
                return;
            }
            if (!hasDay) return;
            // Convert the two local midnights separately. DST days can last 23 or 25 hours.
            start = AsPacific(day);
            end = AsPacific(day.AddDays(1));
            kind = "day";
        }

        static string DelayLabel(Match delay, bool approx)
        {
            return delay.Groups["mode"].Value != "in" || delay.Groups["next"].Success ? "by" : approx ? "around" : "exact";
        }

        static int Number(Match clock, string name)
        {
            return clock.Groups[name].Success ? Int32.Parse(clock.Groups[name].Value, Inv) : 0;
        }

        static DateTimeOffset AsPacific(DateTime local)
        {
            return new DateTimeOffset(local, Zone.GetUtcOffset(local));
        }
    }
}
