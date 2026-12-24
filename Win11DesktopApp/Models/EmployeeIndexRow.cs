namespace Win11DesktopApp.EmployeeModels
{
    public sealed class EmployeeIndexRow
    {
        public string UniqueId { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public string FirmName { get; set; } = string.Empty;
        public string EmployeeFolder { get; set; } = string.Empty;
        public string EmployeeType { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string StartDate { get; set; } = string.Empty;
        public string EndDate { get; set; } = string.Empty;
        public string ContractType { get; set; } = string.Empty;
        public string PositionTitle { get; set; } = string.Empty;
        public string PositionNumber { get; set; } = string.Empty;
        public string Phone { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string PassportNumber { get; set; } = string.Empty;
        public string VisaNumber { get; set; } = string.Empty;
        public string InsuranceNumber { get; set; } = string.Empty;
        public string PassportExpiry { get; set; } = string.Empty;
        public string VisaExpiry { get; set; } = string.Empty;
        public string InsuranceExpiry { get; set; } = string.Empty;
        public string WorkPermitName { get; set; } = string.Empty;
        public string WorkPermitExpiry { get; set; } = string.Empty;
        public string BankAccountNumber { get; set; } = string.Empty;
        public string BankName { get; set; } = string.Empty;
        public bool IsArchived { get; set; }
        public string ArchivedFromFirm { get; set; } = string.Empty;
        public string PhotoPath { get; set; } = string.Empty;
        public bool HasPhoto { get; set; }
        public bool HasPassport { get; set; }
        public bool HasVisa { get; set; }
        public bool HasInsurance { get; set; }
        public string UpdatedAt { get; set; } = string.Empty;
        public int ExtrasVersion { get; set; }
        public string SourceJsonUtc { get; set; } = string.Empty;
        public string BirthDate { get; set; } = string.Empty;
        public bool HasRodneCislo { get; set; }
        public string RodneCislo { get; set; } = string.Empty;
        public string Gender { get; set; } = string.Empty;
        public string Citizenship { get; set; } = string.Empty;
        public string PassportCity { get; set; } = string.Empty;
        public string PassportCountry { get; set; } = string.Empty;
        public string PassportAuthority { get; set; } = string.Empty;
        public string VisaAuthority { get; set; } = string.Empty;
        public string VisaStartDate { get; set; } = string.Empty;
        public string WorkAddressTag { get; set; } = string.Empty;
        public string HighestEducationCode { get; set; } = string.Empty;
        public string AddressLocalStreet { get; set; } = string.Empty;
        public string AddressLocalNumber { get; set; } = string.Empty;
        public string AddressLocalCity { get; set; } = string.Empty;
        public string AddressLocalZip { get; set; } = string.Empty;
        public string AddressAbroadStreet { get; set; } = string.Empty;
        public string AddressAbroadNumber { get; set; } = string.Empty;
        public string AddressAbroadCity { get; set; } = string.Empty;
        public string AddressAbroadZip { get; set; } = string.Empty;
        public string IgnoredDocumentsJson { get; set; } = string.Empty;
        public string CustomDocumentsJson { get; set; } = string.Empty;
        public string FirmHistoryJson { get; set; } = string.Empty;
    }
}
