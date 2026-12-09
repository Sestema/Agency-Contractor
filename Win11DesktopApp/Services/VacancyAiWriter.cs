using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// Builds the request for the AI that writes a vacancy text, and reads its answer.
    /// The AI gets only public data: no firm name, no private notes.
    /// </summary>
    public static class VacancyAiWriter
    {
        public const string SystemPrompt = @"You are a recruiter at a Czech employment agency who writes job adverts for Facebook groups and Viber/Telegram channels.
The readers are people from Ukraine and other countries looking for work in the Czech Republic, often on a phone.

Write EVERY field ONLY in the language given as ""Output language"", whatever language the data or the draft is in
(a draft in Russian or mixed Russian/Ukrainian still gets an answer in the output language).
Job titles may stay in Czech when they have no common translation, but explain them in the output language.

The jobs are in the Czech Republic:
- Money is always in Czech crowns. Write the amount with ""Kč"" exactly as given; never convert it to hryvnias, euros or dollars.
- Hourly pay is written per hour in the output language: ""Kč/год"" in Ukrainian, ""Kč/час"" in Russian, ""Kč/hod"" in Czech, ""CZK/hour"" in English.
  Pay given per month (or per shift) stays per month (or per shift); never recalculate it.
- Names of towns, places and companies are never translated or transliterated: keep them exactly as written, in Latin letters (for example ""Jihlava"", not ""Їглава"").

Rules:
- Use ONLY the facts listed in the data and the draft. Never invent pay, housing, bonuses, dates, tasks, requirements or anything else.
- When something is not listed, do not mention it at all. For example: no ""People needed"" means you do not say who the job suits; no ""Housing"" means you do not mention housing.
- Never mention the employer's company name.
- Short and to the point. No long introductions, no clichés like ""a great opportunity"" or ""dynamic team"".
- Fix spelling and grammar.

Return ONLY a JSON object, no markdown fences, with three fields:
{
  ""conditions"": ""The recruiter's conditions rewritten neatly: one short condition per line (\n between lines), no bullets or emoji, correct spelling, the same facts and numbers, nothing added. Leave out housing when Housing is given as its own field. Empty string when there are no conditions."",
  ""description"": ""2-3 plain sentences about the work itself for a printed poster, only from the data and the draft. No emoji, no pay, no phone, no list. If nothing is known about the work beyond its title, one short sentence."",
  ""ad"": ""A Facebook post, 5-10 short lines: line 1 is a catchy headline with a fitting emoji (what work and where, only if the place is given); then lines starting with ✔ for each listed fact: pay, housing, schedule and other conditions, start date, who is needed; then at most 1 sentence about the work if the draft says something about it; the last line is a call to action with the phone if it is given (📞); when several phones are given, write all of them. Max 5 emoji in total. Plain text, line breaks as \n.""
}";

        /// <summary>The user message: the data of the position and the recruiter's own words.</summary>
        public static string BuildRequest(Vacancy vacancy, string draft, string phone, string phoneNote, string? language = null)
        {
            var sb = new StringBuilder();
            var outputLanguage = language ?? LanguageName(VacancyAdLanguage.Resolve(vacancy.AdLanguage));
            sb.AppendLine($"Output language: {outputLanguage}");
            sb.AppendLine();
            sb.AppendLine("Position data:");
            Add(sb, "Work / position", vacancy.Position);
            Add(sb, "City", vacancy.City);
            var people = new[]
            {
                vacancy.Men > 0 ? $"{vacancy.Men} men" : null,
                vacancy.Women > 0 ? $"{vacancy.Women} women" : null,
                vacancy.Couples > 0 ? $"{vacancy.Couples} married couples" : null,
                vacancy.Anyone > 0 ? $"{vacancy.Anyone} people (men or women)" : null
            }.Where(part => part != null);
            Add(sb, "People needed", string.Join(", ", people));
            Add(sb, "Pay", vacancy.Pay);
            Add(sb, "Start date", FormatDate(vacancy.NeededFrom));
            Add(sb, "Housing", HousingFact(vacancy));
            Add(sb, "Conditions", vacancy.Conditions);
            Add(sb, "Contact phone", string.IsNullOrWhiteSpace(phoneNote) ? phone : $"{phone} ({phoneNote})");
            sb.AppendLine();
            sb.AppendLine("Recruiter's draft (rough notes, may have typos):");
            sb.AppendLine(string.IsNullOrWhiteSpace(draft) ? "(empty)" : draft.Trim());
            sb.AppendLine();
            sb.AppendLine($"Write the conditions, the description and the ad ONLY in {outputLanguage}. Pay in Kč, hourly pay per hour; names of places stay as written.");
            return sb.ToString();
        }

        /// <summary>The same request with a reminder, after an answer in the wrong language.</summary>
        public static string BuildRetryRequest(string request, string languageCode) =>
            request + Environment.NewLine + $"IMPORTANT: your previous answer was not in {LanguageName(languageCode)}. Rewrite every field ONLY in {LanguageName(languageCode)}.";

        /// <summary>
        /// True when the text is plainly in another language than asked: Russian-only letters in
        /// Ukrainian, Ukrainian-only letters in Russian, or a lot of Cyrillic in Czech or English.
        /// </summary>
        public static bool IsWrongLanguage(VacancyAiResult result, string languageCode)
        {
            var text = string.Concat(result.Description, " ", result.Ad, " ", result.Conditions);
            int CountOf(string letters) => text.Count(c => letters.IndexOf(char.ToLowerInvariant(c)) >= 0);
            return languageCode switch
            {
                "uk" => CountOf("ыэъё") > CountOf("іїєґ"),
                "ru" => CountOf("іїєґ") > CountOf("ыэъё"),
                _ => text.Count(c => c >= '\u0400' && c <= '\u04FF') >= 15
            };
        }

        /// <summary>
        /// Prompt for the background of the Facebook picture: only a scene of the work, no letters at all.
        /// The text is put on top by the program, so it is always sharp and exactly the advert's text.
        /// </summary>
        public static string BuildBackgroundPrompt(Vacancy vacancy, AdPictureDesign? design = null)
        {
            design ??= AdPictureDesign.Default;
            var work = string.IsNullOrWhiteSpace(vacancy.Position) ? "general work in a factory or warehouse" : vacancy.Position.Trim();
            var sb = new StringBuilder();
            sb.AppendLine("Create a square (1:1), eye-catching, beautiful picture for a job advert on Facebook.");
            sb.AppendLine($"Style: {design.Style.Prompt}. Lighting: {design.Light}.");
            sb.AppendLine($"Main colors of the scene (work clothes, walls, details, light): {design.Palette.Words}. Colorful and lively, never grey or dull.");
            sb.AppendLine($"It MUST show people doing this work: {work}.");
            if (!string.IsNullOrWhiteSpace(vacancy.Description))
                sb.AppendLine($"About the work: {vacancy.Description.Trim()}");
            sb.AppendLine("Show 2-4 friendly, smiling adult workers in clean work clothes, busy with the work, faces clearly visible, close enough to see them well. Positive, energetic mood; safe modern workplace.");
            sb.AppendLine(design.FreeAreaPrompt);
            sb.AppendLine("ABSOLUTELY NO text: no letters, words, numbers, signs, labels, logos, watermarks or captions anywhere in the picture.");
            return sb.ToString();
        }

        /// <summary>Text of the picture, taken only from the advert.</summary>
        public sealed record AdPictureText(string Headline, System.Collections.Generic.IReadOnlyList<string> Lines, string Phone);

        /// <summary>
        /// Splits the advert for the picture: the first line is the headline, the ✔ lines are the points
        /// (at most 4) and the 📞 line is the phone. Emoji are removed so no empty squares are drawn.
        /// When the advert has no ✔ lines, its other short lines are used.
        /// </summary>
        public static AdPictureText ParseAdForPicture(string? ad)
        {
            var raw = (ad ?? string.Empty).Replace("\r", string.Empty).Split('\n')
                .Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
            if (raw.Count == 0)
                return new AdPictureText(string.Empty, Array.Empty<string>(), string.Empty);

            static bool IsPoint(string line) => line.StartsWith("✔", StringComparison.Ordinal) || line.StartsWith("✓", StringComparison.Ordinal) || line.StartsWith("✅", StringComparison.Ordinal) || line.StartsWith("☑", StringComparison.Ordinal);
            static bool IsPhone(string line) => line.Contains("📞", StringComparison.Ordinal) || line.Contains("☎", StringComparison.Ordinal);

            var headline = StripEmoji(raw[0]);
            var rest = raw.Skip(1).ToList();
            var phoneLine = rest.FirstOrDefault(IsPhone);
            var phone = phoneLine == null ? string.Empty : StripEmoji(phoneLine);

            var points = rest.Where(IsPoint).ToList();
            if (points.Count == 0)
                points = rest.Where(line => !IsPhone(line) && StripEmoji(line).Length is > 0 and <= 60).ToList();
            var lines = points.Select(StripEmoji).Where(line => line.Length > 0).Take(4).ToList();
            return new AdPictureText(headline, lines, phone);
        }

        /// <summary>Removes emoji and pictographs, keeps letters, digits and punctuation.</summary>
        public static string StripEmoji(string text)
        {
            var sb = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (char.IsSurrogate(c))
                    continue;
                if (c is '\uFE0F' or '\u200D' or '\u20E3' || (c >= '\u2190' && c <= '\u21FF') || (c >= '\u2300' && c <= '\u23FF')
                    || (c >= '\u2460' && c <= '\u24FF') || (c >= '\u25A0' && c <= '\u27BF') || (c >= '\u2B00' && c <= '\u2BFF'))
                    continue;
                sb.Append(c);
            }
            return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s{2,}", " ").Trim().TrimStart('-', '•', '*', ':').Trim();
        }

        /// <summary>English name of the interface language, the language the AI writes in.</summary>
        public static string LanguageName(System.Globalization.CultureInfo culture) => LanguageName(culture.TwoLetterISOLanguageName);

        /// <summary>English name of a language code (uk, ru, cs, en).</summary>
        public static string LanguageName(string code) => code switch
        {
            "ru" => "Russian",
            "en" => "English",
            "cs" => "Czech",
            _ => "Ukrainian"
        };

        private static string HousingFact(Vacancy vacancy) => vacancy.Housing switch
        {
            VacancyHousing.Free => "free of charge",
            VacancyHousing.Paid => string.IsNullOrWhiteSpace(vacancy.HousingPrice) ? "provided, paid by the worker" : $"provided, the worker pays {vacancy.HousingPrice.Trim()}",
            VacancyHousing.None => "not provided",
            _ => string.Empty
        };

        /// <summary>
        /// Reads {"conditions","description","ad"}. Code fences are ignored. When the answer is not JSON,
        /// the whole text is taken as the advert and the description stays empty.
        /// </summary>
        public static VacancyAiResult ParseAnswer(string? answer)
        {
            var text = (answer ?? string.Empty).Trim();
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                var firstLine = text.IndexOf('\n');
                text = firstLine >= 0 ? text[(firstLine + 1)..] : string.Empty;
                var fence = text.LastIndexOf("```", StringComparison.Ordinal);
                if (fence >= 0)
                    text = text[..fence];
                text = text.Trim();
            }

            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                try
                {
                    using var doc = JsonDocument.Parse(text[start..(end + 1)]);
                    var root = doc.RootElement;
                    var description = root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? string.Empty : string.Empty;
                    var ad = root.TryGetProperty("ad", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? string.Empty : string.Empty;
                    var conditions = root.TryGetProperty("conditions", out var c) ? ReadLines(c) : string.Empty;
                    if (description.Length > 0 || ad.Length > 0 || conditions.Length > 0)
                        return new VacancyAiResult(description.Trim(), ad.Trim(), conditions);
                }
                catch (JsonException)
                {
                }
            }

            return new VacancyAiResult(string.Empty, text, string.Empty);
        }

        /// <summary>Conditions come as text with line breaks or as a list; bullets are dropped.</summary>
        private static string ReadLines(JsonElement element)
        {
            var lines = element.ValueKind switch
            {
                JsonValueKind.String => (element.GetString() ?? string.Empty).Split('\n'),
                JsonValueKind.Array => element.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? string.Empty).ToArray(),
                _ => Array.Empty<string>()
            };
            return string.Join("\n", lines.Select(line => line.Trim().TrimStart('•', '-', '✔', '✓', '*').Trim()).Where(line => line.Length > 0));
        }

        /// <summary>Text key that tells the user why the AI did not answer.</summary>
        public static string ErrorKey(string? answer)
        {
            var text = (answer ?? string.Empty).ToLowerInvariant();
            if (text.Contains("credits are depleted") || text.Contains("billing") || text.Contains("prepay"))
                return "VacAiErrorCredits";
            if (text.Contains("quota") || text.Contains("rate limit") || text.Contains("resource_exhausted") || text.Contains("429"))
                return "VacAiErrorQuota";
            if (text.Contains("api key") || text.Contains("api_key") || text.Contains("permission") || text.Contains("unauthenticated"))
                return "VacAiErrorKey";
            if (text.Contains("timed out") || text.Contains("network"))
                return "VacAiErrorNetwork";
            return "VacAiError";
        }

        private static void Add(StringBuilder sb, string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                sb.AppendLine($"- {label}: {value.Trim()}");
        }

        private static string FormatDate(string value)
            => DateTime.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date)
                ? date.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture)
                : string.Empty;
    }
}
