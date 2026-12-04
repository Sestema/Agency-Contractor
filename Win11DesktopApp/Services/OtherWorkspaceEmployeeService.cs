using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Helpers;

namespace Win11DesktopApp.Services
{
    /// <summary>A person found in the archive of another workspace folder.</summary>
    public sealed class OtherWorkspacePerson
    {
        public string Folder { get; init; } = string.Empty;
        public string FirmName { get; init; } = string.Empty;

        /// <summary>Folder of the firm the person works in now. Empty for archived people.</summary>
        public string FirmFolderName { get; init; } = string.Empty;
        public bool IsArchived { get; init; }
        public EmployeeData Data { get; init; } = new();

        public string FullName => $"{Data.FirstName} {Data.LastName}".Trim();
    }

    public sealed class OtherWorkspacePeople
    {
        public List<OtherWorkspacePerson> People { get; init; } = new();

        /// <summary>Profiles that could not be read (usually not downloaded from OneDrive yet).</summary>
        public int UnreadableCount { get; init; }
    }

    /// <summary>Documents copied out of the other workspace, by wizard document type.</summary>
    public sealed class ImportedEmployeeFiles
    {
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
        public List<string> Missing { get; } = new();
    }

    /// <summary>
    /// Reads people from the other workspace folders of this PC, so a new employee can be filled in from there.
    /// It only ever reads: the other workspace may be open on another PC, and its database is not touched at all.
    /// </summary>
    public sealed class OtherWorkspaceEmployeeService
    {
        public const string PhotoKey = "photo";

        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

        private readonly AppSettingsService _appSettingsService;
        private readonly CurrentProfileService _currentProfileService;

        public OtherWorkspaceEmployeeService(AppSettingsService appSettingsService, CurrentProfileService currentProfileService)
        {
            _appSettingsService = appSettingsService ?? throw new ArgumentNullException(nameof(appSettingsService));
            _currentProfileService = currentProfileService ?? throw new ArgumentNullException(nameof(currentProfileService));
        }

        /// <summary>
        /// The other workspaces that can be read now. Empty for a signed-in staff member: every workspace has
        /// its own staff logins, and this must not be a way around them.
        /// </summary>
        public IReadOnlyList<WorkspaceItem> GetOtherWorkspaces()
        {
            if (_currentProfileService.CurrentBusinessUser != null && _currentProfileService.CurrentProfile == null)
                return Array.Empty<WorkspaceItem>();

            var settings = _appSettingsService.Settings;
            return (settings.Workspaces ?? new List<AppSettingsService.WorkspaceSetting>())
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Path)
                    && !AppSettingsService.PathsEqual(entry.Path, settings.RootFolderPath)
                    && Directory.Exists(entry.Path))
                .Select(entry => new WorkspaceItem
                {
                    FolderPath = entry.Path,
                    DisplayName = AppSettingsService.SafeWorkspaceDisplayName(entry.Path),
                    IsAvailable = true
                })
                .ToList();
        }

        /// <summary>
        /// People from the archive, sorted by name. Nobody who still works there is returned,
        /// also when an older archive entry of the same person exists.
        /// </summary>
        public static OtherWorkspacePeople ReadPeople(string rootFolder, CancellationToken cancellationToken = default)
        {
            var everyone = ReadEveryone(rootFolder, cancellationToken);
            var working = everyone.People.Where(person => !person.IsArchived).SelectMany(person => IdentityKeys(person.Data)).ToHashSet();
            return new OtherWorkspacePeople
            {
                People = everyone.People
                    .Where(person => person.IsArchived && !IdentityKeys(person.Data).Any(working.Contains))
                    .OrderBy(person => person.Data.LastName, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(person => person.Data.FirstName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList(),
                UnreadableCount = everyone.UnreadableCount
            };
        }

        /// <summary>Everybody in the folder: people who work there and the archive.</summary>
        internal static OtherWorkspacePeople ReadEveryone(string rootFolder, CancellationToken cancellationToken = default)
        {
            var found = new ConcurrentBag<OtherWorkspacePerson>();
            var unreadable = 0;

            Parallel.ForEach(
                FindPersonFolders(rootFolder),
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
                item =>
                {
                    try
                    {
                        var data = SafeFileService.ReadJsonShared<EmployeeData>(Path.Combine(item.Folder, "employee.json"), JsonOptions);
                        if (data == null || string.IsNullOrWhiteSpace($"{data.FirstName}{data.LastName}"))
                            return;

                        found.Add(new OtherWorkspacePerson
                        {
                            Folder = item.Folder,
                            FirmName = ResolveFirmName(data, item.IsArchived, item.FirmFolderName),
                            FirmFolderName = item.FirmFolderName,
                            IsArchived = item.IsArchived,
                            Data = data
                        });
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref unreadable);
                        LoggingService.LogWarning("OtherWorkspaceEmployeeService.ReadPeople", $"{item.Folder}: {ex.Message}");
                    }
                });

            return new OtherWorkspacePeople { People = found.ToList(), UnreadableCount = unreadable };
        }

        internal static IEnumerable<string> IdentityKeys(EmployeeData data)
        {
            var passport = Normalize(data.PassportNumber);
            if (passport.Length > 0)
                yield return "passport:" + passport;

            var birthDate = DateParsingHelper.TryFormatDdMmYyyy(data.BirthDate);
            if (birthDate != null)
                yield return $"person:{Normalize(data.FirstName)}|{Normalize(data.LastName)}|{birthDate}";

            static string Normalize(string? value) => (value ?? string.Empty).Replace(" ", string.Empty).ToUpperInvariant();
        }

        private static List<(string Folder, string FirmFolderName, bool IsArchived)> FindPersonFolders(string rootFolder)
        {
            var result = new List<(string, string, bool)>();
            foreach (var top in Directory.GetDirectories(rootFolder))
            {
                var topName = Path.GetFileName(top);
                if (FolderNames.AllArchiveFolderNames.Contains(topName, StringComparer.OrdinalIgnoreCase))
                {
                    AddPeople(top, string.Empty, isArchived: true);
                    continue;
                }

                foreach (var employeesName in FolderNames.AllEmployeesFolderNames)
                    AddPeople(Path.Combine(top, employeesName), topName, isArchived: false);
            }
            return result;

            void AddPeople(string parent, string firmFolderName, bool isArchived)
            {
                if (!Directory.Exists(parent))
                    return;
                foreach (var folder in Directory.GetDirectories(parent))
                {
                    if (File.Exists(Path.Combine(folder, "employee.json")))
                        result.Add((folder, firmFolderName, isArchived));
                }
            }
        }

        private static string ResolveFirmName(EmployeeData data, bool isArchived, string firmFolderName)
        {
            var fromHistory = data.FirmHistory?.LastOrDefault()?.FirmName;
            if (isArchived && !string.IsNullOrWhiteSpace(data.ArchivedFromFirm))
                return data.ArchivedFromFirm;
            if (!string.IsNullOrWhiteSpace(fromHistory))
                return fromHistory;
            return firmFolderName.Replace('_', ' ');
        }

        /// <summary>
        /// Copies the personal documents into <paramref name="destinationFolder"/> (a temporary folder of this PC).
        /// Files that are not downloaded from OneDrive yet are downloaded by the copy itself.
        /// </summary>
        public static ImportedEmployeeFiles CopyDocuments(OtherWorkspacePerson person, string destinationFolder)
        {
            var result = new ImportedEmployeeFiles();
            Directory.CreateDirectory(destinationFolder);

            // Old profiles may not list their files: find them by name, in memory only.
            var files = new EmployeeFiles
            {
                Passport = person.Data.Files?.Passport ?? string.Empty,
                PassportPage2 = person.Data.Files?.PassportPage2 ?? string.Empty,
                Visa = person.Data.Files?.Visa ?? string.Empty,
                VisaPage2 = person.Data.Files?.VisaPage2 ?? string.Empty,
                Insurance = person.Data.Files?.Insurance ?? string.Empty,
                WorkPermit = person.Data.Files?.WorkPermit ?? string.Empty,
                Photo = person.Data.Files?.Photo ?? string.Empty
            };
            try
            {
                EmployeeService.AutoDiscoverFiles(person.Folder, new EmployeeData
                {
                    FirstName = person.Data.FirstName,
                    LastName = person.Data.LastName,
                    Files = files
                });
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("OtherWorkspaceEmployeeService.CopyDocuments", ex.Message);
            }

            Copy("passport", files.Passport);
            Copy("passport_page2", files.PassportPage2);
            Copy("visa", files.Visa);
            Copy("visa_page2", files.VisaPage2);
            Copy("insurance", files.Insurance);
            Copy("work_permit", files.WorkPermit);
            Copy(PhotoKey, files.Photo);
            return result;

            void Copy(string key, string? fileName)
            {
                if (string.IsNullOrWhiteSpace(fileName))
                    return;
                try
                {
                    var source = Path.Combine(person.Folder, Path.GetFileName(fileName));
                    var target = Path.Combine(destinationFolder, key + Path.GetExtension(source));
                    SafeFileService.CopyFile(source, target);
                    if (new FileInfo(target).Length <= 0)
                        throw new IOException("The copied file is empty.");
                    result.Files[key] = target;
                }
                catch (Exception ex)
                {
                    result.Missing.Add(key);
                    LoggingService.LogWarning("OtherWorkspaceEmployeeService.CopyDocuments", $"{fileName}: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Copies what belongs to the person. Everything that belongs to the job in the other agency
        /// (firm, position, pay, dates, history, notes, signed documents) stays there.
        /// </summary>
        public static void CopyPersonalData(EmployeeData source, EmployeeData target)
        {
            target.FirstName = source.FirstName;
            target.LastName = source.LastName;
            target.BirthDate = source.BirthDate;
            target.HasRodneCisloData = source.HasRodneCisloData;
            target.RodneCislo = source.RodneCislo;
            target.Gender = source.Gender;
            target.HighestEducationCode = source.HighestEducationCode;
            target.Citizenship = source.Citizenship;

            target.PassportNumber = source.PassportNumber;
            target.PassportAuthority = source.PassportAuthority;
            target.PassportCity = source.PassportCity;
            target.PassportCountry = source.PassportCountry;
            target.IssuingCountry = source.IssuingCountry;
            target.PassportExpiry = source.PassportExpiry;

            target.VisaNumber = source.VisaNumber;
            target.VisaAuthority = source.VisaAuthority;
            target.VisaType = source.VisaType;
            target.VisaStartDate = source.VisaStartDate;
            target.VisaExpiry = source.VisaExpiry;

            target.InsuranceCompanyShort = source.InsuranceCompanyShort;
            target.InsuranceCompanyFull = source.InsuranceCompanyFull;
            target.InsuranceNumber = source.InsuranceNumber;
            target.InsuranceExpiry = source.InsuranceExpiry;

            target.WorkPermitName = source.WorkPermitName;
            target.WorkPermitNumber = source.WorkPermitNumber;
            target.WorkPermitType = source.WorkPermitType;
            target.WorkPermitIssueDate = source.WorkPermitIssueDate;
            target.WorkPermitExpiry = source.WorkPermitExpiry;
            target.WorkPermitAuthority = source.WorkPermitAuthority;

            CopyAddress(source.AddressLocal, target.AddressLocal);
            CopyAddress(source.AddressAbroad, target.AddressAbroad);

            target.Phone = source.Phone;
            target.Email = source.Email;
            target.HasBankAccountData = source.HasBankAccountData;
            target.BankAccountNumber = source.BankAccountNumber;
            target.BankName = source.BankName;

            // The new job always starts empty, also when another person was picked before.
            target.StartDate = string.Empty;
            target.ContractSignDate = string.Empty;
        }

        private static void CopyAddress(EmployeeAddress? source, EmployeeAddress target)
        {
            target.Street = source?.Street ?? string.Empty;
            target.Number = source?.Number ?? string.Empty;
            target.City = source?.City ?? string.Empty;
            target.Zip = source?.Zip ?? string.Empty;
        }
    }
}
