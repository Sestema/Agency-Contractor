using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Win11DesktopApp.EmployeeModels
{
    public class CustomSignedDocument
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;
        public string SignDate { get; set; } = string.Empty;
        public string ExpiryDate { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public bool IsHidden { get; set; } = false;
        /// <summary>
        /// Permanent: keep the file in the profile, but stop expiry reminders in Problems.
        /// Core documents (passport/visa/insurance/permit) never use this.
        /// </summary>
        public bool IsClosed { get; set; } = false;
        /// <summary>
        /// Firm where this file was added. Kept after archive/restore so old and new firms stay separate.
        /// </summary>
        public string FirmName { get; set; } = string.Empty;
        /// <summary>
        /// The day when it was added, or made valid again by hand. Empty for documents of older versions:
        /// only for them CustomDocumentValidity compares the date of signing with the end of the work.
        /// </summary>
        public string WatchedSince { get; set; } = string.Empty;
        /// <summary>Closed, of the archive, or of work that is over (CustomDocumentValidity). Only for the screen.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsFinished { get; set; }
        /// <summary>The term has passed, but nobody has closed it. Only for the screen.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsExpired { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsOver => IsFinished || IsExpired;
        [System.Text.Json.Serialization.JsonIgnore]
        public bool CanReopen { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public bool CanFinish { get; set; }
    }

    /// <summary>
    /// Per-employee status for a firm document-package template.
    /// Kept forever per firm (FirmName + TemplateId) so archive/transfer never loses history.
    /// </summary>
    public class RequiredDocumentStatus
    {
        public string FirmName { get; set; } = string.Empty;
        public string TemplateId { get; set; } = string.Empty;
        public string NameSnapshot { get; set; } = string.Empty;
        public bool TrackPresence { get; set; }
        public bool TrackScanned { get; set; }
        public bool IsPresent { get; set; }
        public bool IsScanned { get; set; }
        public string Note { get; set; } = string.Empty;
        /// <summary>Set when the employee returned from the archive; the status then becomes read-only history.</summary>
        public bool IsPeriodClosed { get; set; }
        public string PeriodStart { get; set; } = string.Empty;
        public string PeriodEnd { get; set; } = string.Empty;
    }

    public class EmployeeAddress : INotifyPropertyChanged
    {
        private string _street = string.Empty;
        private string _number = string.Empty;
        private string _city = string.Empty;
        private string _zip = string.Empty;

        public string Street { get => _street; set => Set(ref _street, value); }
        public string Number { get => _number; set => Set(ref _number, value); }
        public string City { get => _city; set => Set(ref _city, value); }
        public string Zip { get => _zip; set => Set(ref _zip, value); }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Set(ref string field, string value, [CallerMemberName] string? name = null)
        {
            value ??= string.Empty;
            if (field == value)
                return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public class EmployeeFiles
    {
        public string Passport { get; set; } = string.Empty;
        public string Visa { get; set; } = string.Empty;
        public string VisaPage2 { get; set; } = string.Empty;
        public string Insurance { get; set; } = string.Empty;
        public string Photo { get; set; } = string.Empty;
        public string PassportPage2 { get; set; } = string.Empty;
        public string WorkPermit { get; set; } = string.Empty;
    }

    public class FirmHistoryEntry
    {
        public string FirmName { get; set; } = string.Empty;
        public string StartDate { get; set; } = string.Empty;
        public string EndDate { get; set; } = string.Empty;
    }

    public class EmployeeData
    {
        /// <summary>
        /// A passport with a second page and no visa: the date in <see cref="VisaExpiry"/> is the one of that page.
        /// Not for ID cards, both sides of them end on the same day.
        /// </summary>
        public bool HasPassportPage2WithoutVisa()
        {
            var profile = DocumentProfileType ?? string.Empty;
            return !HasVisaDocument()
                && (profile.Contains("page2", StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(Files?.PassportPage2))
                && !string.Equals(EuDocumentType, "id_card", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The documents of this person include a visa. Without one the visa fields belong to the second side of the passport or of the ID card.</summary>
        public bool HasVisaDocument()
        {
            var profile = DocumentProfileType ?? string.Empty;
            return profile.Length > 0
                ? profile.Contains("visa", StringComparison.Ordinal)
                : EmployeeType is not ("eu_citizen" or "passport_only");
        }

        public string UniqueId { get; set; } = string.Empty;
        public string EmployeeType { get; set; } = "visa";
        public string DocumentProfileType { get; set; } = string.Empty;
        public string EuDocumentType { get; set; } = "passport";
        public string VisaDocType { get; set; } = "visa_sticker";
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public string BirthDate { get; set; } = string.Empty;
        public bool HasRodneCisloData { get; set; }
        public string RodneCislo { get; set; } = string.Empty;
        public string Gender { get; set; } = "male";
        public string HighestEducationCode { get; set; } = string.Empty;
        public string PassportNumber { get; set; } = string.Empty;
        public string PassportAuthority { get; set; } = string.Empty;
        public string PassportCity { get; set; } = string.Empty;
        public string PassportCountry { get; set; } = string.Empty;
        public string Citizenship { get; set; } = string.Empty;
        public string IssuingCountry { get; set; } = string.Empty;
        public string PassportExpiry { get; set; } = string.Empty;
        public string VisaNumber { get; set; } = string.Empty;
        public string VisaAuthority { get; set; } = string.Empty;
        public string VisaType { get; set; } = string.Empty;
        public string VisaStartDate { get; set; } = string.Empty;
        public string VisaExpiry { get; set; } = string.Empty;
        public string InsuranceCompanyShort { get; set; } = string.Empty;
        public string InsuranceCompanyFull { get; set; } = string.Empty;
        public string InsuranceNumber { get; set; } = string.Empty;
        public string InsuranceExpiry { get; set; } = string.Empty;
        public string WorkPermitName { get; set; } = string.Empty;
        public string WorkPermitNumber { get; set; } = string.Empty;
        public string WorkPermitType { get; set; } = string.Empty;
        public string WorkPermitIssueDate { get; set; } = string.Empty;
        public string WorkPermitExpiry { get; set; } = string.Empty;
        public string WorkPermitAuthority { get; set; } = string.Empty;
        public EmployeeAddress AddressLocal { get; set; } = new EmployeeAddress();
        public EmployeeAddress AddressAbroad { get; set; } = new EmployeeAddress();
        public string WorkAddressTag { get; set; } = string.Empty;
        public string PositionTag { get; set; } = string.Empty;
        public string PositionNumber { get; set; } = string.Empty;
        public decimal MonthlySalaryBrutto { get; set; }
        public decimal HourlySalary { get; set; }
        public string ContractType { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string ProfileNote { get; set; } = string.Empty;
        public bool HasBankAccountData { get; set; }
        public string BankAccountNumber { get; set; } = string.Empty;
        public string BankName { get; set; } = string.Empty;
        public string Department { get; set; } = string.Empty;
        public string Status { get; set; } = "Active";
        public string StartDate { get; set; } = string.Empty;
        public string ContractSignDate { get; set; } = string.Empty;
        public string EndDate { get; set; } = string.Empty;
        public bool IsArchived { get; set; }
        public string ArchivedFromFirm { get; set; } = string.Empty;
        public List<FirmHistoryEntry> FirmHistory { get; set; } = new List<FirmHistoryEntry>();
        public EmployeeFiles Files { get; set; } = new EmployeeFiles();
        public Dictionary<string, string> IgnoredDocuments { get; set; } = new Dictionary<string, string>();
        public List<CustomSignedDocument> CustomDocuments { get; set; } = new List<CustomSignedDocument>();
        public List<RequiredDocumentStatus> RequiredDocumentStatuses { get; set; } = new List<RequiredDocumentStatus>();
    }

    /// <summary>
    /// The two fields of employee.json that the expiry scans need. Unknown properties are
    /// ignored on deserialize, so this reads the same file without touching its format.
    /// "IsFinished" of the own documents is set. LoadEmployeeData is also read-only now; this type still avoids allocating a full
    /// <see cref="EmployeeData"/> on the menu-badge walk.
    /// </summary>
    public class EmployeeExpiryDocuments
    {
        public Dictionary<string, string> IgnoredDocuments { get; set; } = new Dictionary<string, string>();
        public List<CustomSignedDocument> CustomDocuments { get; set; } = new List<CustomSignedDocument>();
    }

    public class EmployeeSummary : INotifyPropertyChanged
    {
        private bool _isSelected;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string UniqueId { get; set; } = string.Empty;
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string PositionTitle { get; set; } = string.Empty;
        public string StartDate { get; set; } = string.Empty;
        /// <summary>
        /// Pre-parsed <see cref="StartDate"/>, computed once when the summary is built (see
        /// EmployeeService.BuildSummary/BuildSummaryFromIndexRow) so sorting/stats don't need to
        /// re-parse the raw date string on every call.
        /// </summary>
        public DateTime? ParsedStartDate { get; set; }
        public string EndDate { get; set; } = string.Empty;
        public string ContractType { get; set; } = string.Empty;
        public string Gender { get; set; } = "male";
        public string PhotoPath { get; set; } = string.Empty;
        public bool HasPhoto { get; set; }
        public bool HasPassport { get; set; }
        public bool HasVisa { get; set; }
        public bool HasInsurance { get; set; }
        public string PassportNumber { get; set; } = string.Empty;
        public string VisaNumber { get; set; } = string.Empty;
        public string InsuranceNumber { get; set; } = string.Empty;
        public string EmployeeFolder { get; set; } = string.Empty;
        public string FirmName { get; set; } = string.Empty;
        public string PassportExpiry { get; set; } = string.Empty;
        public string VisaExpiry { get; set; } = string.Empty;
        public string InsuranceExpiry { get; set; } = string.Empty;
        public string PassportSeverity { get; set; } = "Ok";
        public string VisaSeverity { get; set; } = "Ok";
        /// <summary>The date is not of a visa but of page 2 of the passport. Known only when that date is a problem.</summary>
        public bool IsVisaExpiryOfPassportPage2 { get; set; }
        /// <summary>Whether <see cref="VisaExpiry"/> is a date to watch: people without a visa have none, except for page 2 of the passport.</summary>
        public bool WatchesVisaExpiry =>
            IsVisaExpiryOfPassportPage2 || !string.Equals(EmployeeType, "eu_citizen", StringComparison.OrdinalIgnoreCase);
        public string InsuranceSeverity { get; set; } = "Ok";
        public string WorkPermitSeverity { get; set; } = "Ok";
        public string Status { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;

        public bool HasContacts =>
            !string.IsNullOrWhiteSpace(Phone);

        public string BankAccountNumber { get; set; } = string.Empty;
        public string BankName { get; set; } = string.Empty;
        public string EmployeeType { get; set; } = "visa";
        public string WorkPermitName { get; set; } = string.Empty;
        public string WorkPermitExpiry { get; set; } = string.Empty;

        /// <summary>
        /// Copy display fields from <paramref name="source"/> and notify bindings in-place
        /// (avoids replacing the list item / full firm reload after a single-profile save).
        /// </summary>
        public void ApplyFrom(EmployeeSummary source)
        {
            if (source == null)
                return;

            UniqueId = source.UniqueId;
            FirstName = source.FirstName;
            LastName = source.LastName;
            FullName = source.FullName;
            PositionTitle = source.PositionTitle;
            StartDate = source.StartDate;
            ParsedStartDate = source.ParsedStartDate;
            EndDate = source.EndDate;
            ContractType = source.ContractType;
            Gender = source.Gender;
            PhotoPath = source.PhotoPath;
            HasPhoto = source.HasPhoto;
            HasPassport = source.HasPassport;
            HasVisa = source.HasVisa;
            HasInsurance = source.HasInsurance;
            PassportNumber = source.PassportNumber;
            VisaNumber = source.VisaNumber;
            InsuranceNumber = source.InsuranceNumber;
            EmployeeFolder = source.EmployeeFolder;
            FirmName = source.FirmName;
            PassportExpiry = source.PassportExpiry;
            VisaExpiry = source.VisaExpiry;
            InsuranceExpiry = source.InsuranceExpiry;
            PassportSeverity = source.PassportSeverity;
            VisaSeverity = source.VisaSeverity;
            IsVisaExpiryOfPassportPage2 = source.IsVisaExpiryOfPassportPage2;
            InsuranceSeverity = source.InsuranceSeverity;
            WorkPermitSeverity = source.WorkPermitSeverity;
            Status = source.Status;
            Phone = source.Phone;
            Email = source.Email;
            BankAccountNumber = source.BankAccountNumber;
            BankName = source.BankName;
            EmployeeType = source.EmployeeType;
            WorkPermitName = source.WorkPermitName;
            WorkPermitExpiry = source.WorkPermitExpiry;
            OnPropertyChanged(string.Empty);
        }

        public string Initials
        {
            get
            {
                var first = (FirstName ?? string.Empty).Trim();
                var last = (LastName ?? string.Empty).Trim();
                if (first.Length > 0 && last.Length > 0)
                    return string.Concat(char.ToUpperInvariant(first[0]), char.ToUpperInvariant(last[0]));

                var name = (FullName ?? string.Empty).Trim();
                if (name.Length == 0)
                    return "?";

                var parts = name.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                    return string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]));

                return char.ToUpperInvariant(parts[0][0]).ToString();
            }
        }

        public static (string FirstName, string LastName) SplitFullName(string? fullName)
        {
            var trimmed = (fullName ?? string.Empty).Trim();
            if (trimmed.Length == 0)
                return (string.Empty, string.Empty);

            var spaceIndex = trimmed.IndexOf(' ');
            if (spaceIndex < 0)
                return (trimmed, string.Empty);

            return (trimmed[..spaceIndex], trimmed[(spaceIndex + 1)..].Trim());
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                    return;

                _isSelected = value;
                OnPropertyChanged();
            }
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>
    /// Raised when employee details save/archive/delete so list screens can patch one row
    /// or do a full reload when the set of employees changed.
    /// </summary>
    public sealed class EmployeeDataChangedEventArgs : EventArgs
    {
        public bool RequiresListReload { get; init; }
        public string FirmName { get; init; } = string.Empty;
        public string EmployeeFolder { get; init; } = string.Empty;
        public string UniqueId { get; init; } = string.Empty;
    }

    public class EmployeeDocumentTemp
    {
        public string ImagePath { get; set; } = string.Empty;
        public string PdfPath { get; set; } = string.Empty;
        public string PreviewPath { get; set; } = string.Empty;
        public bool IsPdf { get; set; }
        public string OriginalExtension { get; set; } = string.Empty;
    }
}
