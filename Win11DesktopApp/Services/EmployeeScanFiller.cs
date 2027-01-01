using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Win11DesktopApp.EmployeeModels;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// Puts what the AI has read from a document into the card of an employee. Used by the wizard of a new employee and by the
    /// server for the phones, so both fill the same. Knows nothing about windows.
    /// </summary>
    public sealed class EmployeeScanFiller(EmployeeData card, bool isSingleSideIdCardWithInsurance)
    {
        private EmployeeData Card { get; } = card;

        private static string ToTitleCase(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return s;
            s = s.Trim();
            if (s.Length == 1) return s.ToUpper();
            return char.ToUpper(s[0]) + s[1..].ToLower();
        }

        private static readonly Dictionary<string, string> OblastToCityMap = new(StringComparer.OrdinalIgnoreCase)
        {
            {"ОДЕСЬКА", "Odesa"}, {"ОДЕСЬКА ОБЛ", "Odesa"}, {"ОДЕСЬКА ОБЛА", "Odesa"}, {"ОДЕСЬКА ОБЛАСТЬ", "Odesa"}, {"ODESSA", "Odesa"}, {"ODESKA", "Odesa"},
            {"КИЇВСЬКА", "Kyiv"}, {"КИЇВСЬКА ОБЛ", "Kyiv"}, {"КИЇВСЬКА ОБЛАСТЬ", "Kyiv"}, {"КИЇВ", "Kyiv"}, {"KYIV", "Kyiv"}, {"KIEV", "Kyiv"},
            {"ЛЬВІВСЬКА", "Lviv"}, {"ЛЬВІВСЬКА ОБЛ", "Lviv"}, {"ЛЬВІВСЬКА ОБЛАСТЬ", "Lviv"}, {"LVIV", "Lviv"},
            {"ХАРКІВСЬКА", "Kharkiv"}, {"ХАРКІВСЬКА ОБЛ", "Kharkiv"}, {"ХАРКІВСЬКА ОБЛАСТЬ", "Kharkiv"}, {"KHARKIV", "Kharkiv"},
            {"ДНІПРОПЕТРОВСЬКА", "Dnipro"}, {"ДНІПРОПЕТРОВСЬКА ОБЛ", "Dnipro"}, {"ДНІПРОПЕТРОВСЬКА ОБЛАСТЬ", "Dnipro"}, {"DNIPRO", "Dnipro"},
            {"ЗАПОРІЗЬКА", "Zaporizhzhia"}, {"ЗАПОРІЗЬКА ОБЛ", "Zaporizhzhia"}, {"ЗАПОРІЗЬКА ОБЛАСТЬ", "Zaporizhzhia"},
            {"ВІННИЦЬКА", "Vinnytsia"}, {"ВІННИЦЬКА ОБЛ", "Vinnytsia"}, {"ВІННИЦЬКА ОБЛАСТЬ", "Vinnytsia"},
            {"ПОЛТАВСЬКА", "Poltava"}, {"ПОЛТАВСЬКА ОБЛ", "Poltava"}, {"ПОЛТАВСЬКА ОБЛАСТЬ", "Poltava"},
            {"МИКОЛАЇВСЬКА", "Mykolaiv"}, {"МИКОЛАЇВСЬКА ОБЛ", "Mykolaiv"}, {"МИКОЛАЇВСЬКА ОБЛАСТЬ", "Mykolaiv"},
            {"ЧЕРНІГІВСЬКА", "Chernihiv"}, {"ЧЕРНІГІВСЬКА ОБЛ", "Chernihiv"}, {"ЧЕРНІГІВСЬКА ОБЛАСТЬ", "Chernihiv"},
            {"ЧЕРКАСЬКА", "Cherkasy"}, {"ЧЕРКАСЬКА ОБЛ", "Cherkasy"}, {"ЧЕРКАСЬКА ОБЛАСТЬ", "Cherkasy"},
            {"СУМСЬКА", "Sumy"}, {"СУМСЬКА ОБЛ", "Sumy"}, {"СУМСЬКА ОБЛАСТЬ", "Sumy"},
            {"ЖИТОМИРСЬКА", "Zhytomyr"}, {"ЖИТОМИРСЬКА ОБЛ", "Zhytomyr"}, {"ЖИТОМИРСЬКА ОБЛАСТЬ", "Zhytomyr"},
            {"ХМЕЛЬНИЦЬКА", "Khmelnytskyi"}, {"ХМЕЛЬНИЦЬКА ОБЛ", "Khmelnytskyi"}, {"ХМЕЛЬНИЦЬКА ОБЛАСТЬ", "Khmelnytskyi"},
            {"РІВНЕНСЬКА", "Rivne"}, {"РІВНЕНСЬКА ОБЛ", "Rivne"}, {"РІВНЕНСЬКА ОБЛАСТЬ", "Rivne"},
            {"ВОЛИНСЬКА", "Lutsk"}, {"ВОЛИНСЬКА ОБЛ", "Lutsk"}, {"ВОЛИНСЬКА ОБЛАСТЬ", "Lutsk"},
            {"ТЕРНОПІЛЬСЬКА", "Ternopil"}, {"ТЕРНОПІЛЬСЬКА ОБЛ", "Ternopil"}, {"ТЕРНОПІЛЬСЬКА ОБЛАСТЬ", "Ternopil"},
            {"ІВАНО-ФРАНКІВСЬКА", "Ivano-Frankivsk"}, {"ІВАНО-ФРАНКІВСЬКА ОБЛ", "Ivano-Frankivsk"}, {"ІВАНО-ФРАНКІВСЬКА ОБЛАСТЬ", "Ivano-Frankivsk"},
            {"ЗАКАРПАТСЬКА", "Uzhhorod"}, {"ЗАКАРПАТСЬКА ОБЛ", "Uzhhorod"}, {"ЗАКАРПАТСЬКА ОБЛАСТЬ", "Uzhhorod"},
            {"ЧЕРНІВЕЦЬКА", "Chernivtsi"}, {"ЧЕРНІВЕЦЬКА ОБЛ", "Chernivtsi"}, {"ЧЕРНІВЕЦЬКА ОБЛАСТЬ", "Chernivtsi"},
            {"КІРОВОГРАДСЬКА", "Kropyvnytskyi"}, {"КІРОВОГРАДСЬКА ОБЛ", "Kropyvnytskyi"}, {"КІРОВОГРАДСЬКА ОБЛАСТЬ", "Kropyvnytskyi"},
            {"ХЕРСОНСЬКА", "Kherson"}, {"ХЕРСОНСЬКА ОБЛ", "Kherson"}, {"ХЕРСОНСЬКА ОБЛАСТЬ", "Kherson"},
            {"ДОНЕЦЬКА", "Donetsk"}, {"ДОНЕЦЬКА ОБЛ", "Donetsk"}, {"ДОНЕЦЬКА ОБЛАСТЬ", "Donetsk"},
            {"ЛУГАНСЬКА", "Luhansk"}, {"ЛУГАНСЬКА ОБЛ", "Luhansk"}, {"ЛУГАНСЬКА ОБЛАСТЬ", "Luhansk"},
            {"ОДЕСЬКА ОБЛ./UKR", "Odesa"}, {"ОДЕСЬКА ОБЛ/UKR", "Odesa"},
        };

        private static string NormalizeCity(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw;
            var trimmed = raw.Trim().TrimEnd('.', ',', ' ');
            if (OblastToCityMap.TryGetValue(trimmed, out var city))
                return city;
            foreach (var kvp in OblastToCityMap)
            {
                if (trimmed.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
                    return kvp.Value;
            }
            return ToTitleCase(trimmed);
        }

        private static string NormalizeWorkPermitName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw;
            var s = raw.Trim();

            if (s.IndexOf("osvědčení", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("registrac", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("osvedceni", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Přechodný pobyt";

            if (s.IndexOf("přechodn", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("prechodn", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Přechodný pobyt";

            if (s.IndexOf("ceska obcanka", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("česká občanka", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("občanský průkaz", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("obcansky prukaz", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Ceska obcanka";

            if (s.IndexOf("slovenska obcanka", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("slovenská občanka", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("občiansky preukaz", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("obciansky preukaz", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Slovenska obcanka";

            if (s.IndexOf("trval", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Trvalý pobyt";

            if (s.IndexOf("dočasn", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("ochran", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Dočasná ochrana";

            if (s.IndexOf("strpění", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("strpeni", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Strpění";

            if (s.IndexOf("dowód osobisty", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("dowod osobisty", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("polska obcanka", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Polska obcanka";

            return s;
        }

        private static bool LooksRomanianDocumentValue(string? raw)
        {
            var value = (raw ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(value))
                return false;

            return value.Contains("ROMANIA", StringComparison.OrdinalIgnoreCase)
                || value.Contains("ROUMANIE", StringComparison.OrdinalIgnoreCase)
                || value.Contains("ROU", StringComparison.OrdinalIgnoreCase)
                || value.Contains("ROMANIAN", StringComparison.OrdinalIgnoreCase)
                || value.Contains("ROMANA", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksPolishDocumentValue(string? raw)
        {
            var value = (raw ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(value))
                return false;

            var compact = Regex.Replace(value, @"[^A-Z0-9]+", string.Empty);
            return compact is "POL" or "PL"
                || compact.Contains("POLAND", StringComparison.Ordinal)
                || compact.Contains("POLSKA", StringComparison.Ordinal)
                || compact.Contains("POLSKIE", StringComparison.Ordinal)
                || compact.Contains("POLSKI", StringComparison.Ordinal)
                || compact.Contains("POLISH", StringComparison.Ordinal)
                || compact.Contains("RZECZPOSPOLITA", StringComparison.Ordinal);
        }

        private static bool ShouldAutofillPolishIdCardName(Dictionary<string, string> data)
        {
            if (data.TryGetValue("IssuingCountry", out var issuingCountry)
                && (LooksCzechDocumentValue(issuingCountry) || LooksSlovakDocumentValue(issuingCountry)))
                return false;

            return (data.TryGetValue("IssuingCountry", out issuingCountry) && LooksPolishDocumentValue(issuingCountry))
                || (data.TryGetValue("Citizenship", out var citizenship) && LooksPolishDocumentValue(citizenship));
        }

        private static bool LooksCzechDocumentValue(string? raw)
        {
            var value = (raw ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(value))
                return false;

            return value.Contains("CZECH", StringComparison.OrdinalIgnoreCase)
                || value.Contains("CESKA", StringComparison.OrdinalIgnoreCase)
                || value.Contains("ČESK", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "CZE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "CZ", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksSlovakDocumentValue(string? raw)
        {
            var value = (raw ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(value))
                return false;

            var compact = Regex.Replace(value, @"[^A-Z0-9]+", string.Empty);
            return compact is "SVK" or "SK"
                || compact.Contains("SLOVAK", StringComparison.Ordinal)
                || compact.Contains("SLOVENSK", StringComparison.Ordinal);
        }

        private static bool IsSlovakObcankaKind(IReadOnlyDictionary<string, string> data)
        {
            return data.TryGetValue("CardKind", out var kind)
                && string.Equals(kind.Trim(), "slovenska_obcanka", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldAutofillSlovakCitizenIdName(IReadOnlyDictionary<string, string> data)
        {
            if (IsCzechResidenceKind(data) || IsCeskaObcankaKind(data))
                return false;
            if (IsSlovakObcankaKind(data))
                return true;

            var slovakCitizen = data.TryGetValue("Citizenship", out var citizenship) && LooksSlovakDocumentValue(citizenship);
            var slovakIssuer = data.TryGetValue("IssuingCountry", out var issuingCountry) && LooksSlovakDocumentValue(issuingCountry);
            return slovakCitizen && slovakIssuer;
        }

        private static bool IsCeskaObcankaKind(IReadOnlyDictionary<string, string> data)
        {
            return data.TryGetValue("CardKind", out var kind)
                && string.Equals(kind.Trim(), "ceska_obcanka", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCzechResidenceKind(IReadOnlyDictionary<string, string> data)
        {
            if (data.TryGetValue("CardKind", out var kind)
                && string.Equals(kind.Trim(), "czech_residence", StringComparison.OrdinalIgnoreCase))
                return true;

            return (data.TryGetValue("PassportAuthority", out var authority) && LooksLikeCzechInteriorAuthority(authority))
                || (data.TryGetValue("VisaAuthority", out var visaAuthority) && LooksLikeCzechInteriorAuthority(visaAuthority));
        }

        private static bool LooksLikeCzechInteriorAuthority(string? raw)
        {
            var value = raw ?? string.Empty;
            return value.Contains("MV ČR", StringComparison.OrdinalIgnoreCase)
                || value.Contains("MV CR", StringComparison.OrdinalIgnoreCase)
                || value.Contains("OAMP", StringComparison.OrdinalIgnoreCase)
                || value.Contains("MINISTERSTVO VNITRA", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeMunicipalAuthority(string? raw)
        {
            var value = raw ?? string.Empty;
            return value.Contains("magistr", StringComparison.OrdinalIgnoreCase)
                || value.Contains("obecní", StringComparison.OrdinalIgnoreCase)
                || value.Contains("obecni", StringComparison.OrdinalIgnoreCase)
                || value.Contains("městsk", StringComparison.OrdinalIgnoreCase)
                || value.Contains("mestsk", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldAutofillCzechCitizenIdName(IReadOnlyDictionary<string, string> data)
        {
            if (IsCzechResidenceKind(data) || IsSlovakObcankaKind(data) || HasHardCzechResidenceMarker(data))
                return false;
            if (data.TryGetValue("Citizenship", out var slovakCitizenship) && LooksSlovakDocumentValue(slovakCitizenship)
                && data.TryGetValue("IssuingCountry", out var slovakIssuer) && LooksSlovakDocumentValue(slovakIssuer))
                return false;
            if (IsCeskaObcankaKind(data))
                return true;

            var czechCitizen = data.TryGetValue("Citizenship", out var citizenship) && LooksCzechDocumentValue(citizenship);
            var czechIssuer = data.TryGetValue("IssuingCountry", out var issuingCountry) && LooksCzechDocumentValue(issuingCountry);
            if (czechCitizen && czechIssuer)
                return true;

            return data.TryGetValue("PassportAuthority", out var authority)
                && LooksLikeMunicipalAuthority(authority)
                && !LooksLikeCzechInteriorAuthority(authority);
        }

        private void ApplyCzechCitizenCardName(IReadOnlyDictionary<string, string> data)
        {
            if (!ShouldAutofillCzechCitizenIdName(data))
                return;

            Card.WorkPermitName = "Ceska obcanka";
        }

        private bool ShouldUseCzechResidenceName(IReadOnlyDictionary<string, string> data)
        {
            if (IsSlovakObcankaKind(data))
                return false;
            if (HolderIsCzechCitizen(data) && !HasHardCzechResidenceMarker(data))
                return false;
            if (HasHardCzechResidenceMarker(data))
                return true;

            return HolderIsForeigner(data) && CzechIssuedDocument(data);
        }

        private static bool HasHardCzechResidenceMarker(IReadOnlyDictionary<string, string> data)
        {
            if (IsCzechResidenceKind(data))
                return true;
            if (ParsedTextContains(data, "IRCZE"))
                return true;

            var permitText = data.TryGetValue("WorkPermitName", out var name) ? name : string.Empty;
            return permitText.Contains("druh pobytu", StringComparison.OrdinalIgnoreCase)
                || permitText.Contains("druh povolen", StringComparison.OrdinalIgnoreCase)
                || permitText.Contains("karta trval", StringComparison.OrdinalIgnoreCase)
                || permitText.Contains("karta prechod", StringComparison.OrdinalIgnoreCase)
                || permitText.Contains("karta přechod", StringComparison.OrdinalIgnoreCase);
        }

        private bool HolderIsCzechCitizen(IReadOnlyDictionary<string, string> data)
        {
            if (ParsedTextContains(data, "IRCZE") || IsCzechResidenceKind(data))
                return false;
            if (data.TryGetValue("Citizenship", out var citizenship) && LooksCzechDocumentValue(citizenship))
                return true;
            return LooksCzechDocumentValue(Card.Citizenship);
        }

        private static bool HolderIsForeigner(IReadOnlyDictionary<string, string> data)
        {
            if (!data.TryGetValue("Citizenship", out var citizenship) || string.IsNullOrWhiteSpace(citizenship))
                return false;
            return !LooksCzechDocumentValue(citizenship)
                && !LooksSlovakDocumentValue(citizenship)
                && !LooksPolishDocumentValue(citizenship)
                && !LooksRomanianDocumentValue(citizenship);
        }

        private bool CzechIssuedDocument(IReadOnlyDictionary<string, string> data)
        {
            if (IsCzechResidenceKind(data) || ParsedTextContains(data, "IRCZE"))
                return true;
            if (data.TryGetValue("IssuingCountry", out var issuingCountry) && LooksCzechDocumentValue(issuingCountry))
                return true;
            return LooksCzechDocumentValue(Card.IssuingCountry);
        }

        private static bool ParsedTextContains(IReadOnlyDictionary<string, string> data, string token)
        {
            foreach (var pair in data)
            {
                if (pair.Key.StartsWith("__", StringComparison.Ordinal))
                    continue;
                if ((pair.Value ?? string.Empty).Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private void ApplyCzechResidenceCardName(IReadOnlyDictionary<string, string> data, string? statusFromFront = null)
        {
            var frontStatus = CzechResidenceStatus(statusFromFront);
            if (frontStatus != null)
            {
                Card.WorkPermitName = frontStatus;
                return;
            }

            if (!ShouldUseCzechResidenceName(data))
                return;

            var parsedStatus = CzechResidenceStatus(data.TryGetValue("WorkPermitName", out var parsedName) ? parsedName : string.Empty);
            if (parsedStatus != null)
                Card.WorkPermitName = parsedStatus;
        }

        private static string? CzechResidenceStatus(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            if (text.Contains("prechod", StringComparison.OrdinalIgnoreCase)
                || text.Contains("přechod", StringComparison.OrdinalIgnoreCase)
                || text.Contains("osvědčen", StringComparison.OrdinalIgnoreCase)
                || text.Contains("osvedcen", StringComparison.OrdinalIgnoreCase))
                return "Přechodný pobyt";
            if (text.Contains("trval", StringComparison.OrdinalIgnoreCase))
                return "Trvalý pobyt";
            return null;
        }

        private void ApplyCzechCitizenCardNumber()
        {
            if (!string.Equals(Card.WorkPermitName, "Ceska obcanka", StringComparison.OrdinalIgnoreCase))
                return;

            var number = CzechCitizenDocumentNumber(Card.PassportNumber);
            if (string.IsNullOrEmpty(number))
                number = CzechCitizenDocumentNumber(Card.VisaNumber);
            if (string.IsNullOrEmpty(number))
            {
                if (Card.PassportNumber.Length == 6 && Card.PassportNumber.All(char.IsDigit))
                    Card.PassportNumber = string.Empty;
                return;
            }

            Card.PassportNumber = number;
            Card.VisaNumber = number;
        }

        private void ApplySlovakCitizenCardName(IReadOnlyDictionary<string, string> data)
        {
            if (!ShouldAutofillSlovakCitizenIdName(data))
                return;

            Card.WorkPermitName = "Slovenska obcanka";
        }

        private void ApplySlovakCitizenCardNumber()
        {
            if (!string.Equals(Card.WorkPermitName, "Slovenska obcanka", StringComparison.OrdinalIgnoreCase))
                return;

            var number = SlovakCitizenDocumentNumber(Card.PassportNumber);
            if (string.IsNullOrEmpty(number))
                number = SlovakCitizenDocumentNumber(Card.VisaNumber);
            if (string.IsNullOrEmpty(number))
                return;

            Card.PassportNumber = number;
            Card.VisaNumber = number;
        }

        private void ApplyCzechResidenceCardNumber(IReadOnlyDictionary<string, string> data)
        {
            if (string.Equals(Card.WorkPermitName, "Ceska obcanka", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Card.WorkPermitName, "Slovenska obcanka", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Card.WorkPermitName, "Polska obcanka", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Card.WorkPermitName, "Rumunska obcanka", StringComparison.OrdinalIgnoreCase))
                return;

            var residenceName = (data.TryGetValue("WorkPermitName", out var parsedName) ? parsedName : Card.WorkPermitName) ?? string.Empty;
            var namedResidence = residenceName.Contains("trval", StringComparison.OrdinalIgnoreCase)
                || residenceName.Contains("prechodn", StringComparison.OrdinalIgnoreCase)
                || residenceName.Contains("přechodn", StringComparison.OrdinalIgnoreCase);
            if (!IsCzechResidenceKind(data) && !namedResidence)
                return;

            var number = CzechResidenceDocumentNumber(Card.PassportNumber);
            if (string.IsNullOrEmpty(number))
                number = CzechResidenceDocumentNumber(Card.VisaNumber);
            if (string.IsNullOrEmpty(number) && data.TryGetValue("PassportNumber", out var parsedPassport))
                number = CzechResidenceDocumentNumber(parsedPassport);
            if (string.IsNullOrEmpty(number) && data.TryGetValue("VisaNumber", out var parsedVisa))
                number = CzechResidenceDocumentNumber(parsedVisa);
            if (string.IsNullOrEmpty(number))
            {
                if (Card.PassportNumber.Length == 6 && Card.PassportNumber.All(char.IsDigit))
                    Card.PassportNumber = string.Empty;
                return;
            }

            Card.PassportNumber = number;
            Card.VisaNumber = number;
        }

        private static string CzechResidenceDocumentNumber(string raw)
        {
            var compact = Regex.Replace((raw ?? string.Empty).Trim().ToUpperInvariant(), @"[^A-Z0-9]+", string.Empty);
            if (compact.Length == 9 && compact.All(char.IsDigit))
                return compact;
            if (compact.Length == 10 && compact.All(char.IsDigit))
                return compact[..9];
            return string.Empty;
        }

        private static string SlovakCitizenDocumentNumber(string raw)
        {
            var compact = Regex.Replace((raw ?? string.Empty).Trim().ToUpperInvariant(), @"[^A-Z0-9]+", string.Empty);
            var marker = compact.IndexOf("IDSVK", StringComparison.Ordinal);
            var tail = marker >= 0 ? compact[(marker + 5)..] : compact;
            var match = Regex.Match(tail, @"^[A-Z]{2}\d{6}");
            return match.Success ? match.Value : string.Empty;
        }

        private string NormalizeBirthCity(string raw, bool slovakCard)
        {
            var city = NormalizeCity(raw);
            if (!slovakCard && !string.Equals(Card.WorkPermitName, "Slovenska obcanka", StringComparison.OrdinalIgnoreCase))
                return city;

            var trimmed = Regex.Replace(city, @"\s+\p{L}$", string.Empty).Trim();
            return string.IsNullOrWhiteSpace(trimmed) ? city : trimmed;
        }

        private static string CzechCitizenDocumentNumber(string raw)
        {
            var compact = Regex.Replace((raw ?? string.Empty).Trim().ToUpperInvariant(), @"[^A-Z0-9]+", string.Empty);
            var marker = compact.IndexOf("IDCZE", StringComparison.Ordinal);
            if (marker >= 0 && compact.Length >= marker + 14)
            {
                var fromMrz = compact.Substring(marker + 5, 9);
                if (fromMrz.All(char.IsDigit))
                    return fromMrz;
            }

            if (compact.Length == 9 && compact.All(char.IsDigit))
                return compact;

            if (compact.Length == 10 && compact.All(char.IsDigit))
                return compact[..9];

            return string.Empty;
        }

        private void ApplyCitizenHomeAddress(IReadOnlyDictionary<string, string> data)
        {
            if (!string.Equals(Card.WorkPermitName, "Ceska obcanka", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Card.WorkPermitName, "Slovenska obcanka", StringComparison.OrdinalIgnoreCase))
                return;

            var address = Card.AddressLocal;
            if (!string.IsNullOrWhiteSpace(address.Street)
                || !string.IsNullOrWhiteSpace(address.Number)
                || !string.IsNullOrWhiteSpace(address.City))
                return;

            if (data.TryGetValue("AddressStreet", out var street) && !string.IsNullOrWhiteSpace(street))
                address.Street = street.Trim();
            if (data.TryGetValue("AddressNumber", out var number) && !string.IsNullOrWhiteSpace(number))
                address.Number = number.Trim();
            if (data.TryGetValue("AddressCity", out var city) && !string.IsNullOrWhiteSpace(city))
                address.City = city.Trim();
        }

        private bool ShouldAutofillRomanianIdCardName(Dictionary<string, string> data, int? sourceStepIndex)
        {
            if (sourceStepIndex == 4 || sourceStepIndex == 8)
                return false;

            if (!isSingleSideIdCardWithInsurance)
                return false;

            if (!string.IsNullOrWhiteSpace(Card.WorkPermitName))
                return false;

            return (data.TryGetValue("IssuingCountry", out var issuingCountry) && LooksRomanianDocumentValue(issuingCountry))
                || (data.TryGetValue("Citizenship", out var citizenship) && LooksRomanianDocumentValue(citizenship))
                || (data.TryGetValue("PassportCountry", out var passportCountry) && LooksRomanianDocumentValue(passportCountry));
        }

        public void Apply(string docKey, Dictionary<string, string> data, int? sourceStepIndex = null)
        {
            void Set(string key, Action<string> setter)
            {
                if (AIScanPrompts.IsLowConfidenceField(data, key))
                    return;

                if (data.TryGetValue(key, out var val))
                {
                    if (AIScanPrompts.IsSuspiciousFieldValue(data, key, val))
                        return;

                    setter(val);
                }
            }

            // Of a second page or a visa: the number that is there already stays.
            void SetBirthNumberWhenEmpty()
            {
                if (string.IsNullOrWhiteSpace(Card.RodneCislo))
                    Set("RodneCislo", v => { Card.RodneCislo = v; Card.HasRodneCisloData = true; });
            }

            switch (docKey)
            {
                case "passport":
                    Set("FirstName", v => Card.FirstName = ToTitleCase(v));
                    Set("LastName", v => Card.LastName = ToTitleCase(v));
                    Set("BirthDate", v => Card.BirthDate = v);
                    Set("RodneCislo", v => { Card.RodneCislo = v; Card.HasRodneCisloData = true; });
                    Set("Sex", v => Card.Gender = NormalizeGender(v));
                    Set("PassportNumber", v => Card.PassportNumber = v.ToUpper());
                    Set("PassportAuthority", v => Card.PassportAuthority = v);
                    Set("PassportCity", v => Card.PassportCity = NormalizeCity(v));
                    Set("PassportCountry", v => Card.PassportCountry = ToTitleCase(v));
                    Set("Citizenship", v => Card.Citizenship = ToTitleCase(v));
                    Set("IssuingCountry", v => Card.IssuingCountry = ToTitleCase(v));
                    Set("PassportExpiry", v => Card.PassportExpiry = v);
                    break;

                case "id_card":
                    if (sourceStepIndex == 4 || sourceStepIndex == 8)
                    {
                        Set("PassportNumber", v => Card.VisaNumber = v.ToUpper());
                        Set("VisaNumber", v => Card.VisaNumber = v);
                        Set("PassportAuthority", v => Card.VisaAuthority = v);
                        Set("VisaAuthority", v => Card.VisaAuthority = v);
                        Set("VisaStartDate", v => Card.VisaStartDate = v);
                        Set("PassportExpiry", v => Card.VisaExpiry = v);
                        Set("VisaExpiry", v => Card.VisaExpiry = v);
                        Set("WorkPermitName", v => Card.WorkPermitName = NormalizeWorkPermitName(v));
                        ApplyCzechCitizenCardName(data);
                        ApplySlovakCitizenCardName(data);
                        ApplyCzechResidenceCardName(data);
                        ApplyCzechResidenceCardNumber(data);
                    }
                    else
                    {
                        Set("FirstName", v => Card.FirstName = ToTitleCase(v));
                        Set("LastName", v => Card.LastName = ToTitleCase(v));
                        Set("BirthDate", v => Card.BirthDate = v);
                        Set("RodneCislo", v => { Card.RodneCislo = v; Card.HasRodneCisloData = true; });
                        Set("Sex", v => Card.Gender = NormalizeGender(v));
                        Set("PassportNumber", v => Card.PassportNumber = v.ToUpper());
                        Set("PassportAuthority", v => Card.PassportAuthority = v);
                        Set("PassportCity", v => Card.PassportCity = NormalizeBirthCity(v, ShouldAutofillSlovakCitizenIdName(data)));
                        Set("PassportCountry", v => Card.PassportCountry = ToTitleCase(v));
                        Set("Citizenship", v => Card.Citizenship = ToTitleCase(v));
                        Set("IssuingCountry", v => Card.IssuingCountry = ToTitleCase(v));
                        Set("PassportExpiry", v => Card.PassportExpiry = v);
                        Set("WorkPermitName", v => Card.WorkPermitName = NormalizeWorkPermitName(v));

                        if (ShouldAutofillRomanianIdCardName(data, sourceStepIndex))
                            Card.WorkPermitName = "Rumunska obcanka";

                        if (string.IsNullOrWhiteSpace(Card.WorkPermitName) && ShouldAutofillPolishIdCardName(data))
                            Card.WorkPermitName = "Polska obcanka";

                        ApplyCzechCitizenCardName(data);
                        ApplySlovakCitizenCardName(data);
                        ApplyCzechResidenceCardName(data);
                        ApplyCzechCitizenCardNumber();
                        ApplySlovakCitizenCardNumber();
                        ApplyCzechResidenceCardNumber(data);

                        if (isSingleSideIdCardWithInsurance)
                            Card.VisaExpiry = string.Empty;
                    }
                    break;

                case "insurance":
                    Set("InsuranceCompanyShort", v => Card.InsuranceCompanyShort = v);
                    Set("InsuranceCompanyCode", v => ApplyNormalizedInsuranceCompany(v, v, null, null));
                    Set("InsuranceCompanyFull", v => ApplyNormalizedInsuranceCompany(v, null, null, v));
                    Set("InsuranceCompanyRaw", v => ApplyNormalizedInsuranceCompany(v, null, null, null));
                    Set("InsuranceNumber", v => Card.InsuranceNumber = v);
                    Set("InsuranceExpiry", v => Card.InsuranceExpiry = v);
                    NormalizeInsuranceCompanyFields();
                    break;

                case "visa":
                    SetBirthNumberWhenEmpty();
                    Set("Sex", v => Card.Gender = NormalizeGender(v));
                    Set("VisaNumber", v => Card.VisaNumber = v);
                    Set("VisaAuthority", v => Card.VisaAuthority = v);
                    Set("VisaType", v => Card.VisaType = v);
                    Set("VisaStartDate", v => Card.VisaStartDate = v);
                    Set("VisaExpiry", v => Card.VisaExpiry = v);
                    Set("WorkPermitName", v => Card.WorkPermitName = NormalizeWorkPermitName(v));
                    break;

                case "permit":
                    Set("Sex", v => Card.Gender = NormalizeGender(v));
                    Set("WorkPermitNumber", v => Card.WorkPermitNumber = v);
                    Set("WorkPermitType", v => Card.WorkPermitType = v);
                    Set("WorkPermitIssueDate", v => Card.WorkPermitIssueDate = v);
                    Set("WorkPermitExpiry", v => Card.WorkPermitExpiry = v);
                    Set("WorkPermitAuthority", v => Card.WorkPermitAuthority = v);
                    break;

                case "passport2":
                    SetBirthNumberWhenEmpty();
                    if (sourceStepIndex == 4 || sourceStepIndex == 8)
                    {
                        Set("VisaNumber", v => Card.VisaNumber = v);
                        Set("VisaStartDate", v => Card.VisaStartDate = v);
                        Set("VisaExpiry", v => Card.VisaExpiry = v);
                        Set("VisaAuthority", v => Card.VisaAuthority = v);
                        Set("WorkPermitName", v => Card.WorkPermitName = NormalizeWorkPermitName(v));
                    }
                    else
                    {
                        Set("WorkPermitName", v => Card.WorkPermitName = NormalizeWorkPermitName(v));
                        Set("PassportCity", v => Card.PassportCity = NormalizeCity(v));
                        Set("PassportCountry", v => Card.PassportCountry = ToTitleCase(v));
                        Set("VisaAuthority", v => Card.PassportAuthority = v);
                    }
                    break;

                case "id_card_back":
                    var residenceNameFromFront = Card.WorkPermitName;
                    var keepCeskaObcanka = string.Equals(Card.WorkPermitName, "Ceska obcanka", StringComparison.OrdinalIgnoreCase)
                        && !IsCzechResidenceKind(data);
                    var keepSlovenskaObcanka = string.Equals(Card.WorkPermitName, "Slovenska obcanka", StringComparison.OrdinalIgnoreCase)
                        && !IsCzechResidenceKind(data);
                    Set("WorkPermitName", v => Card.WorkPermitName = NormalizeWorkPermitName(v));
                    Set("PassportCity", v => Card.PassportCity = NormalizeBirthCity(v, keepSlovenskaObcanka || ShouldAutofillSlovakCitizenIdName(data)));
                    Set("PassportCountry", v => Card.PassportCountry = ToTitleCase(v));
                    Set("PassportAuthority", v => Card.PassportAuthority = v);
                    Set("RodneCislo", v => { Card.RodneCislo = v; Card.HasRodneCisloData = true; });

                    if (string.IsNullOrWhiteSpace(Card.WorkPermitName) && ShouldAutofillPolishIdCardName(data))
                        Card.WorkPermitName = "Polska obcanka";

                    if (keepSlovenskaObcanka || ShouldAutofillSlovakCitizenIdName(data))
                        Card.WorkPermitName = "Slovenska obcanka";
                    else if (keepCeskaObcanka || ShouldAutofillCzechCitizenIdName(data))
                        Card.WorkPermitName = "Ceska obcanka";
                    ApplyCzechResidenceCardName(data, residenceNameFromFront);
                    ApplyCitizenHomeAddress(data);

                    if (sourceStepIndex == 4 || sourceStepIndex == 8)
                    {
                        Set("VisaNumber", v => Card.VisaNumber = v);
                        Set("PassportAuthority", v => Card.VisaAuthority = v);
                        Set("PassportNumber", v =>
                        {
                            if (string.IsNullOrWhiteSpace(Card.PassportNumber))
                                Card.PassportNumber = v.ToUpper();
                        });
                        Set("VisaStartDate", v => Card.VisaStartDate = v);
                        Set("VisaExpiry", v => Card.VisaExpiry = v);
                    }

                    ApplyCzechCitizenCardNumber();
                    ApplySlovakCitizenCardNumber();
                    ApplyCzechResidenceCardNumber(data);
                    break;

                case "visa2":
                    SetBirthNumberWhenEmpty();
                    if (sourceStepIndex == 4 || sourceStepIndex == 8)
                    {
                        Set("VisaNumber", v => Card.VisaNumber = v);
                        Set("VisaStartDate", v => Card.VisaStartDate = v);
                        Set("VisaExpiry", v => Card.VisaExpiry = v);
                        Set("VisaAuthority", v => Card.VisaAuthority = v);
                        Set("WorkPermitName", v => Card.WorkPermitName = NormalizeWorkPermitName(v));
                    }
                    else
                    {
                        Set("WorkPermitName", v => Card.WorkPermitName = NormalizeWorkPermitName(v));
                    }
                    break;
            }
        }

        /// <summary>
        /// A new back of an ID card: who issued it stands also where the visa is, but the form asks for it once. What a person has written there
        /// differently stays. "was": the issuer before the change.
        /// </summary>
        public static bool TakeIssuerOfBack(EmployeeData card, string? was)
        {
            var (visa, issuer) = ((card.VisaAuthority ?? string.Empty).Trim(), (card.PassportAuthority ?? string.Empty).Trim());
            if (issuer.Length == 0 || visa == issuer || visa.Length > 0 && visa != (was ?? string.Empty).Trim())
                return false;
            card.VisaAuthority = issuer;
            return true;
        }

        public void NormalizeInsuranceCompanyFields()
        {
            var option = InsuranceCompanyNormalizer.Normalize(
                Card.InsuranceCompanyShort,
                shortName: Card.InsuranceCompanyShort,
                fullName: Card.InsuranceCompanyFull);

            if (option != null)
            {
                Card.InsuranceCompanyShort = option.ShortName;
                Card.InsuranceCompanyFull = option.FullName;
            }
        }

        private void ApplyNormalizedInsuranceCompany(string rawValue, string? code, string? shortName, string? fullName)
        {
            var option = InsuranceCompanyNormalizer.Normalize(rawValue, code, shortName, fullName);
            if (option != null)
            {
                Card.InsuranceCompanyShort = option.ShortName;
                Card.InsuranceCompanyFull = option.FullName;
            }
            else if (!string.IsNullOrWhiteSpace(rawValue))
            {
                Card.InsuranceCompanyShort = rawValue.Trim();
                if (string.IsNullOrWhiteSpace(Card.InsuranceCompanyFull))
                    Card.InsuranceCompanyFull = string.Empty;
            }
        }

        private static string NormalizeGender(string? value)
        {
            var normalized = (value ?? string.Empty).Trim().ToUpperInvariant();
            return normalized switch
            {
                "F" or "FEMALE" or "Ž" or "Z" or "K" => "female",
                "M" or "MALE" => "male",
                _ => string.Empty
            };
        }
    }
}
