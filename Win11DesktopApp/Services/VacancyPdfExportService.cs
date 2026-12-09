using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    /// <summary>Words used in the PDF, in the current language of the app.</summary>
    public sealed class VacancyPdfLabels
    {
        public string Urgent { get; init; } = "ТЕРМІНОВО";
        public string FromFmt { get; init; } = "з {0}";
        public string MenFmt { get; init; } = "{0} чол.";
        public string WomenFmt { get; init; } = "{0} жін.";
        public string CouplesFmt { get; init; } = "{0} пари";
        public string AnyoneFmt { get; init; } = "{0} будь-хто";
        public string ListTitle { get; init; } = "Вільні вакансії";
        public string NeedFmt { get; init; } = "Потрібно: {0}";
        public string Conditions { get; init; } = "Умови";
        public string Contact { get; init; } = "Контакт";
        public string TotalFmt { get; init; } = "Разом: {0}";
        public string Shifts { get; init; } = "Зміни";
        public string Start { get; init; } = "Старт";
    }

    /// <summary>One position as job seekers see it: no firm name, no private notes.</summary>
    public sealed class VacancyPdfItem
    {
        /// <summary>Shown only in the list of all positions; the poster leaves it out.</summary>
        public string FirmName { get; init; } = string.Empty;
        public string Position { get; init; } = string.Empty;
        public string City { get; init; } = string.Empty;
        public string Pay { get; init; } = string.Empty;
        public string NeededFrom { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public IReadOnlyList<string> Conditions { get; init; } = Array.Empty<string>();
        public int Men { get; init; }
        public int Women { get; init; }
        public int Couples { get; init; }
        public int Anyone { get; init; }
        /// <summary>The housing line (also the first of <see cref="Conditions"/>), or empty.</summary>
        public string Housing { get; init; } = string.Empty;
        /// <summary>Start within a week: the list card gets a red stripe and the «urgent» word.</summary>
        public bool IsUrgent { get; init; }
    }

    public static class VacancyPdfExportService
    {
        private const string Green = "#1D9E75";
        private const string GreenDark = "#0F6E56";
        private const string Ink = "#2C2C2A";
        private const string Muted = "#5F5E5A";
        private const string Line = "#D3D1C7";
        private const string BlueBg = "#E6F1FB";
        private const string BlueText = "#0C447C";
        private const string PinkBg = "#FBEAF0";
        private const string PinkText = "#72243E";
        private const string PurpleBg = "#EEEDFE";
        private const string PurpleText = "#3C3489";
        private const string GreyBg = "#F1EFE8";
        private const string GreenBg = "#E1F5EE";
        private const string GreenText = "#085041";

        /// <summary>A bright A4 poster for one position.</summary>
        public static void GeneratePoster(string outputPath, VacancyPdfItem item, VacancyPageSettings contact, VacancyPdfLabels labels)
        {
            Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(0);
                    page.DefaultTextStyle(style => style.FontFamily("Segoe UI").FontSize(14).FontColor(Ink));

                    page.Content().Column(column =>
                    {
                        column.Item().Background(Green).PaddingHorizontal(40).PaddingVertical(34).Column(header =>
                        {
                            var top = string.IsNullOrWhiteSpace(item.NeededFrom)
                                ? labels.Urgent
                                : $"{labels.Urgent} · {string.Format(CultureInfo.CurrentCulture, labels.FromFmt, item.NeededFrom)}";
                            header.Item().Text(top).FontSize(13).Bold().FontColor(Colors.White).LetterSpacing(0.05f);
                            header.Item().PaddingTop(6).Text(item.Position).FontSize(36).Bold().FontColor(Colors.White);
                            if (!string.IsNullOrWhiteSpace(item.City))
                                header.Item().PaddingTop(4).Text(item.City).FontSize(18).FontColor(Colors.White);
                        });

                        column.Item().PaddingHorizontal(40).PaddingTop(28).Column(body =>
                        {
                            if (!string.IsNullOrWhiteSpace(item.Pay))
                                body.Item().Text(item.Pay).FontSize(40).Bold().FontColor(GreenDark);

                            body.Item().PaddingTop(12).Row(row =>
                            {
                                foreach (var (text, bg, fg) in Chips(item, labels))
                                    row.AutoItem().PaddingRight(8).Background(bg).PaddingHorizontal(14).PaddingVertical(6)
                                        .Text(text).FontSize(16).Bold().FontColor(fg);
                            });

                            if (!string.IsNullOrWhiteSpace(item.Description))
                                body.Item().PaddingTop(22).Text(item.Description).FontSize(15).LineHeight(1.35f);

                            if (item.Conditions.Count > 0)
                            {
                                body.Item().PaddingTop(22).Text(labels.Conditions).FontSize(13).Bold().FontColor(Muted);
                                foreach (var condition in item.Conditions)
                                {
                                    body.Item().PaddingTop(8).Row(row =>
                                    {
                                        row.ConstantItem(26).Text("•").FontSize(20).Bold().FontColor(Green);
                                        row.RelativeItem().Text(condition).FontSize(17);
                                    });
                                }
                            }
                        });
                    });

                    page.Footer().PaddingHorizontal(40).PaddingBottom(36).Column(footer =>
                    {
                        footer.Item().LineHorizontal(1).LineColor(Line);
                        footer.Item().PaddingTop(14).Row(row =>
                        {
                            row.RelativeItem().Column(left =>
                            {
                                foreach (var phone in contact.Phones())
                                    left.Item().Text(phone).FontSize(contact.Phones().Count > 1 ? 22 : 28).Bold();
                                if (!string.IsNullOrWhiteSpace(contact.ContactNote))
                                    left.Item().Text(contact.ContactNote).FontSize(14).FontColor(Muted);
                            });
                            if (!string.IsNullOrWhiteSpace(contact.AgencyName))
                                row.AutoItem().AlignBottom().Text(contact.AgencyName).FontSize(13).FontColor(Muted);
                        });
                    });
                });
            }).GeneratePdf(outputPath);
        }

        /// <summary>
        /// A square 1080×1080 PNG in the poster's style for Facebook and Viber: position, city, pay, who is
        /// needed, a few conditions and the phone. Text that does not fit is scaled down, never cut.
        /// </summary>
        public static byte[] GenerateSquareImage(VacancyPdfItem item, VacancyPageSettings contact, VacancyPdfLabels labels)
        {
            var images = Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(540, 540, Unit.Point);
                    page.Margin(0);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(style => style.FontFamily("Segoe UI").FontSize(14).FontColor(Ink));

                    page.Header().Background(Green).PaddingHorizontal(30).PaddingVertical(22).Column(header =>
                    {
                        var top = string.IsNullOrWhiteSpace(item.NeededFrom)
                            ? labels.Urgent
                            : $"{labels.Urgent} · {string.Format(CultureInfo.CurrentCulture, labels.FromFmt, item.NeededFrom)}";
                        header.Item().Text(top).FontSize(12).Bold().FontColor(Colors.White).LetterSpacing(0.05f);
                        header.Item().PaddingTop(4).Text(item.Position).FontSize(30).Bold().FontColor(Colors.White).LineHeight(1.1f);
                        if (!string.IsNullOrWhiteSpace(item.City))
                            header.Item().PaddingTop(2).Text(item.City).FontSize(16).FontColor(Colors.White);
                    });

                    page.Content().PaddingHorizontal(30).PaddingTop(24).PaddingBottom(12).ScaleToFit().Column(body =>
                    {
                        if (!string.IsNullOrWhiteSpace(item.Pay))
                            body.Item().Text(item.Pay).FontSize(50).Bold().FontColor(GreenDark);

                        var chips = Chips(item, labels).ToList();
                        if (chips.Count > 0)
                        {
                            body.Item().PaddingTop(12).Inlined(inlined =>
                            {
                                inlined.Spacing(6);
                                foreach (var (text, bg, fg) in chips)
                                    inlined.Item().Background(bg).PaddingHorizontal(12).PaddingVertical(5)
                                        .Text(text).FontSize(18).Bold().FontColor(fg);
                            });
                        }

                        foreach (var condition in item.Conditions.Where(line => !string.IsNullOrWhiteSpace(line)).Take(5))
                        {
                            body.Item().PaddingTop(12).Text(text =>
                            {
                                text.Span("✓  ").FontSize(21).Bold().FontColor(Green);
                                text.Span(condition.Trim()).FontSize(21);
                            });
                        }
                    });

                    page.Footer().Background(GreenBg).PaddingHorizontal(30).PaddingVertical(14).Row(row =>
                    {
                        row.RelativeItem().AlignMiddle().Column(left =>
                        {
                            foreach (var phone in contact.Phones())
                                left.Item().Text(phone).FontSize(contact.Phones().Count > 1 ? 19 : 24).Bold().FontColor(GreenText);
                            if (!string.IsNullOrWhiteSpace(contact.ContactNote))
                                left.Item().Text(contact.ContactNote).FontSize(12).FontColor(GreenDark);
                        });
                        if (!string.IsNullOrWhiteSpace(contact.AgencyName))
                            row.AutoItem().AlignBottom().Text(contact.AgencyName).FontSize(12).FontColor(GreenDark);
                    });
                });
            }).GenerateImages(new ImageGenerationSettings { ImageFormat = ImageFormat.Png, RasterDpi = 144 });
            return images.First();
        }

        /// <summary>
        /// All given positions on A4 pages, one card per position: firm and pay on top, then position and
        /// city, how many people are still needed and a few words about the work. A card never splits.
        /// </summary>
        public static void GenerateList(string outputPath, IReadOnlyList<VacancyPdfItem> items, VacancyPageSettings contact, VacancyPdfLabels labels, string subtitle)
        {
            Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(0);
                    page.DefaultTextStyle(style => style.FontFamily("Segoe UI").FontSize(12).FontColor(Ink));

                    page.Header().Background(Green).PaddingHorizontal(36).PaddingVertical(22).Column(header =>
                    {
                        header.Item().Text(labels.ListTitle).FontSize(28).Bold().FontColor(Colors.White);
                        var sub = string.Join(" · ", new[] { subtitle, contact.AgencyName }.Where(text => !string.IsNullOrWhiteSpace(text)));
                        if (sub.Length > 0)
                            header.Item().Text(sub).FontSize(13).FontColor(Colors.White);
                    });

                    page.Content().PaddingHorizontal(36).PaddingVertical(18).Column(column =>
                    {
                        column.Spacing(12);
                        foreach (var item in items)
                            column.Item().ShowEntire().Element(card => Card(card, item, labels));
                    });

                    page.Footer().Background(GreenBg).PaddingHorizontal(36).PaddingVertical(12).Row(row =>
                    {
                        row.RelativeItem().AlignMiddle().Text(text =>
                        {
                            if (contact.Phones().Count > 0)
                                text.Span(string.Join("  ·  ", contact.Phones())).FontSize(18).Bold().FontColor(GreenText);
                            if (!string.IsNullOrWhiteSpace(contact.ContactNote))
                                text.Span("   " + contact.ContactNote).FontSize(12).FontColor(GreenDark);
                        });
                        row.AutoItem().AlignMiddle().Text(text =>
                        {
                            text.CurrentPageNumber().FontSize(10).FontColor(GreenDark);
                            text.Span(" / ").FontSize(10).FontColor(GreenDark);
                            text.TotalPages().FontSize(10).FontColor(GreenDark);
                        });
                    });
                });
            }).GeneratePdf(outputPath);
        }

        private const string Red = "#E24B4A";
        private const string CardLine = "#B4B2A9";

        /// <summary>
        /// One position of the list: firm, city and position, the pay plate, how many men / women / couples /
        /// anyone are needed (solid coloured chips), shifts · start · housing, and one or two sentences about the work.
        /// </summary>
        private static void Card(IContainer container, VacancyPdfItem item, VacancyPdfLabels labels)
        {
            container.Border(1).BorderColor(CardLine).Background(Colors.White).Row(stripe =>
            {
                stripe.ConstantItem(6).Background(item.IsUrgent ? Red : Green);
                stripe.RelativeItem().PaddingHorizontal(14).PaddingVertical(11).Column(card =>
                {
                    card.Item().Row(row =>
                    {
                        row.RelativeItem().Column(title =>
                        {
                            var firm = string.IsNullOrWhiteSpace(item.FirmName) ? item.Position : item.FirmName;
                            title.Item().Text(text =>
                            {
                                text.Span(firm).FontSize(16).Bold();
                                if (item.IsUrgent)
                                    text.Span("   " + labels.Urgent).FontSize(10).Bold().FontColor(Red);
                            });
                            title.Item().PaddingTop(2).Text(text =>
                            {
                                if (!string.IsNullOrWhiteSpace(item.City))
                                    text.Span(item.City.Trim()).FontSize(13).Bold().FontColor(GreenDark);
                                if (!string.IsNullOrWhiteSpace(item.FirmName) && !string.IsNullOrWhiteSpace(item.Position))
                                {
                                    if (!string.IsNullOrWhiteSpace(item.City))
                                        text.Span("  ·  ").FontSize(13).FontColor(Muted);
                                    text.Span(item.Position.Trim()).FontSize(13);
                                }
                            });
                        });
                        if (!string.IsNullOrWhiteSpace(item.Pay))
                            row.AutoItem().AlignTop().PaddingLeft(10).Background(Green).PaddingHorizontal(11).PaddingVertical(6)
                                .Text(item.Pay.Trim()).FontSize(16).Bold().FontColor(Colors.White);
                    });

                    var chips = PeopleChips(item, labels).ToList();
                    if (chips.Count > 0)
                    {
                        card.Item().PaddingTop(8).Row(row =>
                        {
                            foreach (var (text, bg, fg) in chips)
                                row.AutoItem().PaddingRight(6).Background(bg).PaddingHorizontal(9).PaddingVertical(3)
                                    .Text(text).FontSize(12.5f).Bold().FontColor(fg);
                        });
                    }

                    var shifts = ShiftText(item);
                    if (shifts.Length > 0 || !string.IsNullOrWhiteSpace(item.NeededFrom) || item.Housing.Length > 0)
                    {
                        card.Item().PaddingTop(7).Text(text =>
                        {
                            var first = true;
                            void Part(string label, string value)
                            {
                                if (string.IsNullOrWhiteSpace(value))
                                    return;
                                if (!first)
                                    text.Span("   ·   ").FontSize(12).FontColor(Muted);
                                first = false;
                                if (label.Length > 0)
                                    text.Span(label + ": ").FontSize(12).Bold();
                                text.Span(value.Trim().Replace("/", "/\u2060")).FontSize(12); // no line break right after «/»
                            }
                            Part(labels.Shifts, shifts);
                            Part(labels.Start, item.NeededFrom);
                            Part(string.Empty, item.Housing.Replace(" ", "\u00A0")); // the housing stays on one line
                        });
                    }

                    var about = ShortText(item.Description, 170);
                    if (about.Length > 0)
                        card.Item().PaddingTop(5).Text(about).FontSize(11.5f).FontColor("#444441").LineHeight(1.3f);
                });
            });
        }

        /// <summary>Solid chips: blue men, pink women, violet couples, grey anyone, and the total.</summary>
        private static IEnumerable<(string Text, string Bg, string Fg)> PeopleChips(VacancyPdfItem item, VacancyPdfLabels labels)
        {
            var kinds = 0;
            if (item.Men > 0) { kinds++; yield return (string.Format(CultureInfo.CurrentCulture, labels.MenFmt, item.Men), "#378ADD", Colors.White); }
            if (item.Women > 0) { kinds++; yield return (string.Format(CultureInfo.CurrentCulture, labels.WomenFmt, item.Women), "#D4537E", Colors.White); }
            if (item.Couples > 0) { kinds++; yield return (string.Format(CultureInfo.CurrentCulture, labels.CouplesFmt, item.Couples), "#7F77DD", Colors.White); }
            if (item.Anyone > 0) { kinds++; yield return (string.Format(CultureInfo.CurrentCulture, labels.AnyoneFmt, item.Anyone), "#5F5E5A", Colors.White); }
            var total = item.Men + item.Women + item.Anyone + 2 * item.Couples;
            if (kinds > 1 || item.Couples > 0)
                yield return (string.Format(CultureInfo.CurrentCulture, labels.TotalFmt, total), GreyBg, Ink);
        }

        private static readonly System.Text.RegularExpressions.Regex ShiftWords = new(
            @"зм[іi]н|смен|sm[eě]n|shift|\d\s*(год|час|hod|h\b|hour)|дн(ів|і|я)|дней|dn[ůu]|days",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>Lines of the conditions about shifts and hours (not the housing), joined with commas.</summary>
        internal static string ShiftText(VacancyPdfItem item)
            => string.Join(", ", item.Conditions
                .Select(line => (line ?? string.Empty).Trim().TrimEnd('.'))
                .Where(line => line.Length > 0 && line != item.Housing && !line.Contains("житл", StringComparison.OrdinalIgnoreCase)
                               && !line.Contains("жиль", StringComparison.OrdinalIgnoreCase) && !line.Contains("ubytov", StringComparison.OrdinalIgnoreCase)
                               && ShiftWords.IsMatch(line))
                .Distinct());

        /// <summary>The first sentences of the text up to about <paramref name="max"/> letters, cut at a sentence end.</summary>
        internal static string ShortText(string? text, int max)
        {
            var value = System.Text.RegularExpressions.Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
            if (value.Length <= max)
                return value;
            var end = value.LastIndexOfAny(new[] { '.', '!', '?' }, max);
            if (end > 10)
                return value[..(end + 1)];
            var space = value.LastIndexOf(' ', max);
            return (space > 0 ? value[..space] : value[..max]).TrimEnd(',', ';', ':') + "…";
        }

        /// <summary>A few words about the work: the description, or the conditions when there is none.</summary>
        internal static string AboutText(VacancyPdfItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.Description))
                return item.Description.Trim();
            return string.Join(" · ", item.Conditions.Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => line.Trim()));
        }

        private static IEnumerable<(string Text, string Bg, string Fg)> Chips(VacancyPdfItem item, VacancyPdfLabels labels)
        {
            if (item.Men > 0) yield return (string.Format(CultureInfo.CurrentCulture, labels.MenFmt, item.Men), BlueBg, BlueText);
            if (item.Women > 0) yield return (string.Format(CultureInfo.CurrentCulture, labels.WomenFmt, item.Women), PinkBg, PinkText);
            if (item.Couples > 0) yield return (string.Format(CultureInfo.CurrentCulture, labels.CouplesFmt, item.Couples), PurpleBg, PurpleText);
            if (item.Anyone > 0) yield return (string.Format(CultureInfo.CurrentCulture, labels.AnyoneFmt, item.Anyone), GreyBg, Ink);
        }
    }
}
