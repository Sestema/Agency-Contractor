using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Win11DesktopApp.Models
{
    public class CandidateData
    {
        public string UniqueId { get; set; } = Guid.NewGuid().ToString();
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public string PassportNumber { get; set; } = string.Empty;
        public string PassportExpiry { get; set; } = string.Empty;
        public string PassportCity { get; set; } = string.Empty;
        public string PassportCountry { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string DesiredPosition { get; set; } = string.Empty;
        /// <summary>The firm the candidate wants; empty: any.</summary>
        public string DesiredFirm { get; set; } = string.Empty;
        /// <summary>From which day they can start (dd.MM.yyyy); empty: any.</summary>
        public string AvailableFrom { get; set; } = string.Empty;
        public string LocationPreference { get; set; } = "all";
        public string LocationDetails { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
        public string DateAdded { get; set; } = DateTime.Now.ToString("yyyy-MM-dd");
        public CandidateFiles Files { get; set; } = new();
        /// <summary>What a newer program has written: this one keeps it.</summary>
        [JsonExtensionData] public Dictionary<string, JsonElement>? More { get; set; }
    }

    public class CandidateFiles
    {
        public string Photo { get; set; } = string.Empty;
        public string Passport { get; set; } = string.Empty;
        // The additional documents: only pictures, beside the passport and the photo.
        public string PassportPage2 { get; set; } = string.Empty;
        public string IdCardPage2 { get; set; } = string.Empty;
        public string Visa { get; set; } = string.Empty;
        public string Insurance { get; set; } = string.Empty;
        [JsonExtensionData] public Dictionary<string, JsonElement>? More { get; set; }

        /// <summary>The additional documents in the order of the screen.</summary>
        public static readonly string[] Papers = [nameof(PassportPage2), nameof(IdCardPage2), nameof(Visa), nameof(Insurance)];
        public static bool IsSecondSide(string kind) => kind is nameof(PassportPage2) or nameof(IdCardPage2);

        /// <summary>The name of the file without its ending; the server uses the same.</summary>
        public static string BaseNameOf(string kind) => kind switch
        {
            nameof(PassportPage2) => "passport_page2",
            nameof(IdCardPage2) => "idcard_page2",
            nameof(Visa) => "visa",
            nameof(Insurance) => "insurance",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        public string NameOf(string kind) => kind switch
        {
            nameof(PassportPage2) => PassportPage2,
            nameof(IdCardPage2) => IdCardPage2,
            nameof(Visa) => Visa,
            nameof(Insurance) => Insurance,
            _ => string.Empty
        };

        public void Rename(string kind, string name)
        {
            switch (kind)
            {
                case nameof(PassportPage2): PassportPage2 = name; break;
                case nameof(IdCardPage2): IdCardPage2 = name; break;
                case nameof(Visa): Visa = name; break;
                case nameof(Insurance): Insurance = name; break;
            }
        }
    }

    public class CandidateSummary
    {
        public string FullName { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string DesiredPosition { get; set; } = string.Empty;
        public string DesiredFirm { get; set; } = string.Empty;
        public string AvailableFrom { get; set; } = string.Empty;
        /// <summary>The firm and the day in one line; empty when there is neither.</summary>
        public string Wish { get; set; } = string.Empty;
        public bool HasWish => Wish.Length > 0;
        public bool HasFirm => !string.IsNullOrWhiteSpace(DesiredFirm);
        public string LocationPreference { get; set; } = string.Empty;
        public string LocationDetails { get; set; } = string.Empty;
        public string DateAdded { get; set; } = string.Empty;
        public string PassportNumber { get; set; } = string.Empty;
        public string PassportCountry { get; set; } = string.Empty;
        public string PhotoPath { get; set; } = string.Empty;
        public bool HasPhoto { get; set; }
        public string CandidateFolder { get; set; } = string.Empty;
    }
}
