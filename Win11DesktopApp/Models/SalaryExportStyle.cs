using System;
using System.Collections.Generic;
using System.Linq;

namespace Win11DesktopApp.Models
{
    /// <summary>
    /// Look of the salary report. One style serves Excel, PDF and the preview card, so all three match.
    /// «Classic» is drawn by the original export code; its colours here are only for the preview.
    /// </summary>
    public sealed class SalaryExportStyle
    {
        public string Key { get; init; } = string.Empty;
        public string NameKey { get; init; } = string.Empty;

        public string TitleText { get; init; } = "#1F2933";
        public string HeaderBack { get; init; } = "#FFFFFF";
        public string HeaderText { get; init; } = "#1F2933";
        /// <summary>The header and the totals are marked by strong lines instead of a fill.</summary>
        public bool StrongLines { get; init; }
        /// <summary>The title, every firm name and every table stand in a frame, with light lines between the cells.</summary>
        public bool Framed { get; init; }
        public string BandBack { get; init; } = "#FFFFFF";
        public string BandText { get; init; } = "#1F2933";
        /// <summary>The whole row of a person who is already paid.</summary>
        public string PaidRowBack { get; init; } = "#FFFFFF";
        public string Line { get; init; } = "#D9DEE4";
        public string NetBack { get; init; } = string.Empty;
        public string NetText { get; init; } = "#1F2933";
        public string AdvanceText { get; init; } = "#A32D2D";
        public string MutedText { get; init; } = "#6B7280";
        public string PaidText { get; init; } = "#0F6E56";
        public string TotalBack { get; init; } = "#FFFFFF";
        public string TotalText { get; init; } = "#1F2933";
        /// <summary>Expenses and statistics at the end of the report.</summary>
        public string BlockBack { get; init; } = "#F1F3F5";
        public string BlockText { get; init; } = "#1F2933";

        /// <summary>«Paid» / «Waiting» with a coloured background instead of a tick.</summary>
        public bool StatusAsText { get; init; }
        /// <summary>An empty box for the unpaid, to tick by hand on paper.</summary>
        public bool UnpaidBox { get; init; }

        public bool IsClassic => Key == SalaryExportStyles.ClassicKey;
    }

    public static class SalaryExportStyles
    {
        public const string ClassicKey = "classic";
        public const string CalmKey = "calm";
        public const string BrightKey = "bright";
        public const string PrintKey = "print";
        public const string SeaKey = "sea";

        public const string StatusPaidBack = "#E1F5EE";
        public const string StatusPaidText = "#085041";
        public const string StatusWaitingBack = "#FAEEDA";
        public const string StatusWaitingText = "#633806";

        public static IReadOnlyList<SalaryExportStyle> All { get; } = new[]
        {
            new SalaryExportStyle
            {
                Key = ClassicKey,
                NameKey = "FinExportStyleClassic",
                TitleText = "#000000",
                HeaderBack = "#4472C4",
                HeaderText = "#FFFFFF",
                BandBack = "#D9E2F3",
                BandText = "#2F5496",
                PaidRowBack = "#E8F5E9",
                Line = "#B0B0B0",
                NetText = "#1565C0",
                AdvanceText = "#C62828",
                PaidText = "#2E7D32",
                TotalBack = "#FFF9C4",
                TotalText = "#000000",
                BlockBack = "#FFF2CC",
                BlockText = "#E65100"
            },
            new SalaryExportStyle
            {
                Key = CalmKey,
                NameKey = "FinExportStyleCalm",
                TitleText = "#2F5496",
                HeaderText = "#2F5496",
                StrongLines = true,
                Framed = true,
                BandBack = "#D9E3F3",
                BandText = "#2F5496",
                PaidRowBack = "#EDF4FC",
                Line = "#C3CFE2",
                NetText = "#185FA5",
                TotalText = "#2F5496",
                BlockBack = "#EEF2F9",
                BlockText = "#2F5496"
            },
            new SalaryExportStyle
            {
                Key = BrightKey,
                NameKey = "FinExportStyleBright",
                TitleText = "#1F3864",
                HeaderBack = "#1F3864",
                HeaderText = "#FFFFFF",
                Framed = true,
                BandBack = "#D9E2F3",
                BandText = "#1F3864",
                PaidRowBack = "#EAF7F1",
                Line = "#C3CFE2",
                NetBack = "#E8F0FB",
                NetText = "#0C447C",
                TotalBack = "#1F3864",
                TotalText = "#FFFFFF",
                BlockBack = "#D9E2F3",
                BlockText = "#1F3864",
                StatusAsText = true
            },
            new SalaryExportStyle
            {
                Key = PrintKey,
                NameKey = "FinExportStylePrint",
                TitleText = "#111111",
                HeaderText = "#111111",
                StrongLines = true,
                Framed = true,
                BandBack = "#D6D6D6",
                BandText = "#111111",
                PaidRowBack = "#F0F0F0",
                Line = "#BDBDBD",
                NetText = "#111111",
                AdvanceText = "#111111",
                MutedText = "#444444",
                PaidText = "#111111",
                TotalText = "#111111",
                BlockBack = "#E4E4E4",
                BlockText = "#111111",
                UnpaidBox = true
            },
            new SalaryExportStyle
            {
                Key = SeaKey,
                NameKey = "FinExportStyleSea",
                TitleText = "#085041",
                HeaderBack = "#085041",
                HeaderText = "#FFFFFF",
                Framed = true,
                BandBack = "#C2E8DA",
                BandText = "#085041",
                PaidRowBack = "#E9F7F2",
                Line = "#A6D3C4",
                NetBack = "#C9EEE1",
                NetText = "#04342C",
                TotalBack = "#085041",
                TotalText = "#FFFFFF",
                BlockBack = "#E1F5EE",
                BlockText = "#085041"
            }
        };

        /// <summary>An unknown key (empty, or from a newer version) means the usual look.</summary>
        public static SalaryExportStyle Get(string? key)
            => All.FirstOrDefault(s => string.Equals(s.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? All[0];
    }
}
