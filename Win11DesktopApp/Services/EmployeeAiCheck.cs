using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Helpers;

namespace Win11DesktopApp.Services
{
    public enum AiCheckKind
    {
        /// <summary>The card and the document say the same.</summary>
        Same,
        /// <summary>The card has nothing, the document has it.</summary>
        Empty,
        /// <summary>The same word, only the document has the marks over the letters.</summary>
        Letters,
        Different,
        /// <summary>A name that differs by a letter or two: more likely a mistake of the AI, so it is not offered for the card.</summary>
        Similar,
        Unsure
    }

    public sealed record AiCheckItem(AiCheckKind Kind, string Field, string Current, string Suggested);

    /// <summary>
    /// The AI check of the documents of an employee: which file is read with which prompt, and how the answer is compared with the card.
    /// The server uses this file as well, so that the check on the phone finds the same as the one here.
    /// </summary>
    public static class EmployeeAiCheck
    {
        public static readonly string[] DocumentTypes = { "passport", "visa", "insurance", "permit" };

        public static string PromptKeyOf(string documentType, EmployeeData data)
        {
            return documentType switch
            {
                "passport" => IsEuIdCard(data) ? "id_card" : "passport",
                "visa" => VisaPromptKey(data),
                _ => documentType
            };
        }

        public static string FileOf(string documentType, EmployeeData data)
        {
            return documentType switch
            {
                "passport" => data.Files?.Passport ?? string.Empty,
                "visa" => VisaKindOf(data) switch
                {
                    "Visa" => data.Files?.Visa ?? string.Empty,
                    "VisaPage2" => data.Files?.VisaPage2 ?? string.Empty,
                    "PassportPage2" => data.Files?.PassportPage2 ?? string.Empty,
                    _ => string.Empty
                },
                "insurance" => data.Files?.Insurance ?? string.Empty,
                "permit" => data.Files?.WorkPermit ?? string.Empty,
                _ => string.Empty
            };
        }

        /// <summary>
        /// Which file is read for the visa fields. Without a visa it is the second side of the passport or of the ID card, as the card shows it:
        /// a file that is still written down as the visa is then an old one. Empty: there is none.
        /// </summary>
        private static string VisaKindOf(EmployeeData data)
        {
            (string Kind, string? File)[] files = data.HasVisaDocument()
                ? new[] { ("Visa", data.Files?.Visa), ("VisaPage2", data.Files?.VisaPage2), ("PassportPage2", data.Files?.PassportPage2) }
                : new[] { ("PassportPage2", data.Files?.PassportPage2), ("Visa", data.Files?.Visa), ("VisaPage2", data.Files?.VisaPage2) };
            return files.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.File)).Kind ?? string.Empty;
        }

        /// <summary>As what the card shows the file of the visa fields: the second side may be written down as the visa.</summary>
        public static string ShownVisaKind(EmployeeData data) =>
            VisaKindOf(data) is var kind && kind == "Visa" && !data.HasVisaDocument() ? "PassportPage2" : kind;

        /// <summary>What is compared, besides the names and the birth date that every document may have.</summary>
        public static string[] FieldsOf(string documentType, EmployeeData data)
        {
            return documentType switch
            {
                "passport" => new[] { "PassportNumber", "RodneCislo", "PassportExpiry", "PassportAuthority", "PassportCity", "PassportCountry", "Citizenship", "IssuingCountry" }
                    .Concat(IsEuIdCard(data) ? new[] { "WorkPermitName" } : Array.Empty<string>()).Append("Gender").ToArray(),
                "visa" => new[] { "RodneCislo" }
                    .Concat(IsEuIdCard(data) ? new[] { "PassportAuthority", "PassportCity", "PassportCountry", "WorkPermitName" } : Array.Empty<string>())
                    .Concat(new[] { "VisaNumber", "VisaStartDate", "VisaExpiry", "VisaAuthority" })
                    .Concat(!IsEuIdCard(data) && ShownVisaKind(data) == "PassportPage2" ? new[] { "WorkPermitName", "PassportCity", "PassportCountry" } : Array.Empty<string>()).ToArray(),
                "insurance" => new[] { "InsuranceCompanyShort", "InsuranceNumber", "InsuranceExpiry" },
                "permit" => new[] { "WorkPermitNumber", "WorkPermitIssueDate", "WorkPermitExpiry", "WorkPermitAuthority" },
                _ => Array.Empty<string>()
            };
        }

        public static string CurrentOf(EmployeeData data, string fieldKey)
        {
            var value = fieldKey switch
            {
                "FirstName" => data.FirstName,
                "LastName" => data.LastName,
                "BirthDate" => data.BirthDate,
                "RodneCislo" => data.HasRodneCisloData ? data.RodneCislo : string.Empty,
                "PassportNumber" => data.PassportNumber,
                "PassportExpiry" => data.PassportExpiry,
                "PassportAuthority" => data.PassportAuthority,
                "PassportCity" => data.PassportCity,
                "PassportCountry" => data.PassportCountry,
                "Citizenship" => data.Citizenship,
                "IssuingCountry" => data.IssuingCountry,
                "WorkPermitName" => data.WorkPermitName,
                "Gender" => data.Gender,
                "VisaNumber" => data.VisaNumber,
                "VisaStartDate" => data.VisaStartDate,
                "VisaExpiry" => data.VisaExpiry,
                "VisaAuthority" => data.VisaAuthority,
                "InsuranceCompanyShort" => data.InsuranceCompanyShort,
                "InsuranceNumber" => data.InsuranceNumber,
                "InsuranceExpiry" => data.InsuranceExpiry,
                "WorkPermitNumber" => data.WorkPermitNumber,
                "WorkPermitIssueDate" => data.WorkPermitIssueDate,
                "WorkPermitExpiry" => data.WorkPermitExpiry,
                "WorkPermitAuthority" => data.WorkPermitAuthority,
                _ => string.Empty
            };
            return value ?? string.Empty;
        }

        /// <summary>The documents write the gender as a letter.</summary>
        public static string GenderOf(IReadOnlyDictionary<string, string> extracted) =>
            TryGet(extracted, "Sex", out var sex) ? AIScanPrompts.NormalizeScanGender(sex) : string.Empty;

        /// <summary>"extracted": the answer of the AI after AIScanPrompts.ValidateAndCleanParsedFields.</summary>
        public static List<AiCheckItem> Compare(string documentType, EmployeeData data, IReadOnlyDictionary<string, string> extracted)
        {
            var found = new List<AiCheckItem>();
            var hasFirst = TryGet(extracted, "FirstName", out var firstName);
            var hasLast = TryGet(extracted, "LastName", out var lastName);
            var isSwapped = hasFirst && hasLast && NamesMatch(firstName, data.LastName) && NamesMatch(lastName, data.FirstName);
            if (hasFirst && !isSwapped)
                AddName("FirstName", firstName);
            if (hasLast && !isSwapped)
                AddName("LastName", lastName);
            if (TryGet(extracted, "BirthDate", out var birthDate))
                Add(ValuesMatch("BirthDate", data.BirthDate, birthDate) ? AiCheckKind.Same : AiCheckKind.Different, "BirthDate", birthDate);

            foreach (var field in FieldsOf(documentType, data))
            {
                if (field == "Gender")
                    AddGender();
                else
                    AddField(extracted, field);
            }
            return found;

            void Add(AiCheckKind kind, string field, string suggested) => found.Add(new AiCheckItem(kind, field, CurrentOf(data, field), suggested));

            void AddName(string field, string suggested)
            {
                var current = CurrentOf(data, field);
                Add(!NamesMatch(suggested, current) ? IsLikelyNameOcrSlip(current, suggested) ? AiCheckKind.Similar : AiCheckKind.Different
                    : IsDiacriticUpgrade(current, suggested) ? AiCheckKind.Letters : AiCheckKind.Same, field, suggested);
            }

            void AddGender()
            {
                var gender = GenderOf(extracted);
                if (gender.Length == 0)
                    return;
                var overlay = new Dictionary<string, string>(extracted, StringComparer.OrdinalIgnoreCase) { ["Gender"] = gender };
                if (extracted.TryGetValue(AIScanPrompts.ConfidencePrefix + "Sex", out var confidence))
                    overlay[AIScanPrompts.ConfidencePrefix + "Gender"] = confidence;
                AddField(overlay, "Gender");
            }

            void AddField(IReadOnlyDictionary<string, string> values, string field)
            {
                var current = CurrentOf(data, field);
                // The back of an ID card says once who issued it; the card has it in two places.
                var source = field == "VisaAuthority" && documentType == "visa" && IsEuIdCard(data) && string.IsNullOrWhiteSpace(current) && !TryGet(values, field, out _)
                    ? "PassportAuthority" : field;
                if (!TryGet(values, source, out var suggested))
                    return;
                if (field == "RodneCislo" && IsNumberOfAnotherCountry(current, suggested))
                    return;
                Add(AIScanPrompts.IsLowConfidenceField(values, source) || AIScanPrompts.IsSuspiciousFieldValue(values, source, suggested, current) ? AiCheckKind.Unsure
                    : string.IsNullOrWhiteSpace(current) ? AiCheckKind.Empty
                    : !ValuesMatch(field, current, suggested) ? AiCheckKind.Different
                    : IsDiacriticUpgrade(current, suggested) ? AiCheckKind.Letters : AiCheckKind.Same, field, suggested);
            }
        }

        /// <summary>
        /// The number of the own country ("20001009-08996", PESEL, CNP: eleven digits and more) beside a Czech birth number (nine or ten). A person may
        /// have both, and the card keeps one: that is no mistake.
        /// </summary>
        public static bool IsNumberOfAnotherCountry(string? current, string? suggested)
        {
            var (one, other) = ((current ?? string.Empty).Count(char.IsDigit), (suggested ?? string.Empty).Count(char.IsDigit));
            return one is 9 or 10 && other >= 11 || other is 9 or 10 && one >= 11;
        }

        private static string VisaPromptKey(EmployeeData data)
        {
            if (IsEuIdCard(data))
                return "id_card_back";

            if (ShownVisaKind(data) == "PassportPage2")
                return "passport2";

            return string.Equals(data.VisaDocType, "id_card", StringComparison.OrdinalIgnoreCase)
                ? "visa2"
                : "visa";
        }

        public static bool IsEuIdCard(EmployeeData data)
        {
            return string.Equals(data.EmployeeType, "eu_citizen", StringComparison.OrdinalIgnoreCase)
                && string.Equals(data.EuDocumentType, "id_card", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>As the value goes into the card.</summary>
        public static string ToSave(string fieldKey, string value)
        {
            if (string.Equals(fieldKey, "FirstName", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "LastName", StringComparison.OrdinalIgnoreCase))
                return FormatPersonName(value);

            if (fieldKey.EndsWith("Expiry", StringComparison.OrdinalIgnoreCase)
                || fieldKey.EndsWith("IssueDate", StringComparison.OrdinalIgnoreCase)
                || fieldKey.EndsWith("StartDate", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "BirthDate", StringComparison.OrdinalIgnoreCase))
            {
                return DateParsingHelper.TryFormatDdMmYyyy(value) ?? value?.Trim() ?? string.Empty;
            }

            return value?.Trim() ?? string.Empty;
        }

        private static string FormatPersonName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var textInfo = CultureInfo.InvariantCulture.TextInfo;
            var normalized = value.Trim().ToLowerInvariant();
            normalized = string.Join(" ", normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries));

            return string.Join(" ", normalized
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => string.Join("-", part
                    .Split('-', StringSplitOptions.RemoveEmptyEntries)
                    .Select(piece => textInfo.ToTitleCase(piece)))));
        }

        private static bool TryGet(IReadOnlyDictionary<string, string> source, string key, out string value)
        {
            if (source.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                value = raw.Trim();
                return true;
            }

            value = string.Empty;
            return false;
        }

        public static bool ValuesMatch(string fieldKey, string current, string suggested)
        {
            if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(suggested))
                return false;

            if (fieldKey.EndsWith("Expiry", StringComparison.OrdinalIgnoreCase)
                || fieldKey.EndsWith("IssueDate", StringComparison.OrdinalIgnoreCase)
                || fieldKey.EndsWith("StartDate", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "BirthDate", StringComparison.OrdinalIgnoreCase))
            {
                var currentDate = DateParsingHelper.TryParseDate(current);
                var suggestedDate = DateParsingHelper.TryParseDate(suggested);
                if (currentDate != null && suggestedDate != null)
                    return currentDate.Value.Date == suggestedDate.Value.Date;
            }

            if (fieldKey.Contains("Number", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "RodneCislo", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(NormalizeDocumentNumber(current), NormalizeDocumentNumber(suggested), StringComparison.OrdinalIgnoreCase);
            }

            if (string.Equals(fieldKey, "FirstName", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fieldKey, "LastName", StringComparison.OrdinalIgnoreCase))
                return NamesMatch(current, suggested);

            if (string.Equals(FoldDiacritics(current), FoldDiacritics(suggested), StringComparison.OrdinalIgnoreCase))
                return true;

            return (string.Equals(fieldKey, "PassportCountry", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fieldKey, "Citizenship", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fieldKey, "IssuingCountry", StringComparison.OrdinalIgnoreCase))
                && CountryOf(current) is { Length: > 0 } country && country == CountryOf(suggested);
        }

        /// <summary>One name for a country, whatever language or code it is written in; empty when it is not known.</summary>
        private static string CountryOf(string value)
        {
            var letters = string.Concat(FoldDiacritics(value).Where(char.IsLetter));
            if (AIScanPrompts.TryNormalizeKnownCountry(letters, out var known))
                return known;

            return letters switch
            {
                "UKRAJINA" or "UKRAJINSKA" or "UKRAJINSKE" or "УКРАІНА" or "УКРАИНА" => "Ukraine",
                "CESKO" or "CESKA" or "CESKE" or "CR" or "ЧЕХІЯ" or "ЧЕХИЯ" => "Czech Republic",
                "RUMUNSKO" or "RUMUNSKA" or "RUMUNSKE" or "РУМУНІЯ" or "РУМЫНИЯ" => "Romania",
                "SLOVENSKO" or "SLOVENSKA" or "SLOVENSKE" or "SLOVENSKAREPUBLIKA" or "СЛОВАЧЧИНА" or "СЛОВАКИЯ" => "Slovakia",
                "POLSKO" or "ПОЛЬЩА" or "ПОЛЬША" => "Poland",
                "NEMECKO" or "NEMECKA" or "NEMECKE" or "НІМЕЧЧИНА" or "ГЕРМАНИЯ" => "Germany",
                "MADARSKO" or "MADARSKA" or "MADARSKE" or "MAGYARORSZAG" or "УГОРЩИНА" or "ВЕНГРИЯ" => "Hungary",
                "MOLDAVSKO" or "MOLDAVSKA" or "MOLDAVSKE" or "REPUBLICAMOLDOVA" or "МОЛДОВА" => "Moldova",
                _ => string.Empty
            };
        }

        private static bool IsDiacriticUpgrade(string current, string suggested)
        {
            if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(suggested))
                return false;

            if (!string.Equals(FoldDiacritics(current), FoldDiacritics(suggested), StringComparison.OrdinalIgnoreCase))
                return false;

            return CountDiacriticMarks(suggested) > CountDiacriticMarks(current);
        }

        // The server runs without the tables of Windows that take the marks off the letters: there Normalize changes nothing,
        // and "MV ČR" and "MV CR" were two different values. These are the letters of the documents that are read.
        private const string MarkedLetters = "ÁÀÂÄÃÅĀĂĄÇĆČĈĊĎÉÈÊËĒĔĖĘĚĜĞĠĢĤÍÌÎÏĨĪĬĮĴĶĹĻĽŃÑŅŇÓÒÔÖÕŌŎŐŔŖŘŚŜŞŠȘŢŤȚÚÙÛÜŨŪŬŮŰŲŴÝŶŸŹŻŽЙЇЁЎЃЌ",
            BareLetters = "AAAAAAAAACCCCCDEEEEEEEEEGGGGHIIIIIIIIJKLLLNNNNOOOOOOOORRRSSSSSTTTUUUUUUUUUUWYYYZZZИІЕУГК";

        /// <summary>Every mark stands as a character of its own after its letter.</summary>
        internal static string Decompose(string value, bool hasTables)
        {
            var normalized = hasTables ? value.Normalize(NormalizationForm.FormD) : value;
            var builder = new StringBuilder(normalized.Length + 8);
            foreach (var ch in normalized)
            {
                var upper = char.ToUpperInvariant(ch);
                var at = MarkedLetters.IndexOf(upper);
                if (at < 0)
                    builder.Append(ch);
                else
                    builder.Append(ch == upper ? BareLetters[at] : char.ToLowerInvariant(BareLetters[at])).Append('\u0301');
            }

            return builder.ToString();
        }

        private static readonly bool HasTables = "\u010C".Normalize(NormalizationForm.FormD).Length > 1;

        private static string FoldDiacritics(string value)
        {
            var normalized = Decompose(value.Trim(), HasTables);
            var builder = new StringBuilder(normalized.Length);
            foreach (var ch in normalized)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                    builder.Append(ch);
            }

            return string.Join(" ", builder.ToString().ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }

        private static int CountDiacriticMarks(string value)
        {
            var normalized = Decompose(value, HasTables);
            var count = 0;
            foreach (var ch in normalized)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                    count++;
            }

            return count;
        }

        private static bool NamesMatch(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return true;

            return string.Equals(NormalizeName(left), NormalizeName(right), StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeName(string value)
        {
            var normalized = FoldDiacritics(value)
                .Replace('-', ' ')
                .Replace('’', '\'')
                .Replace('`', '\'')
                .Replace('´', '\'');

            return string.Join(" ", normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        private static string NormalizeDocumentNumber(string value)
        {
            return new string(value.Trim().ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        }

        private static bool IsLikelyNameOcrSlip(string profileValue, string documentValue)
        {
            var left = NormalizeName(profileValue).Replace(" ", string.Empty, StringComparison.Ordinal);
            var right = NormalizeName(documentValue).Replace(" ", string.Empty, StringComparison.Ordinal);
            if (left.Length < 4 || right.Length < 4)
                return false;

            // Allow up to a 2-character length gap (e.g. a dropped double letter like "rr" -> "r",
            // or a missing vowel) in addition to a short edit distance, so common AI/OCR misreads
            // of longer names surface as a soft "check manually" warning instead of a hard mismatch.
            if (Math.Abs(left.Length - right.Length) > 2)
                return false;

            return DamerauLevenshteinDistance(left, right) <= 2;
        }

        private static int DamerauLevenshteinDistance(string source, string target)
        {
            var distances = new int[source.Length + 1, target.Length + 1];

            for (var i = 0; i <= source.Length; i++)
                distances[i, 0] = i;

            for (var j = 0; j <= target.Length; j++)
                distances[0, j] = j;

            for (var i = 1; i <= source.Length; i++)
            {
                for (var j = 1; j <= target.Length; j++)
                {
                    var cost = source[i - 1] == target[j - 1] ? 0 : 1;
                    distances[i, j] = Math.Min(
                        Math.Min(distances[i - 1, j] + 1, distances[i, j - 1] + 1),
                        distances[i - 1, j - 1] + cost);

                    if (i > 1
                        && j > 1
                        && source[i - 1] == target[j - 2]
                        && source[i - 2] == target[j - 1])
                    {
                        distances[i, j] = Math.Min(distances[i, j], distances[i - 2, j - 2] + 1);
                    }
                }
            }

            return distances[source.Length, target.Length];
        }
    }
}
