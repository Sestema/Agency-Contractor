using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Models;
using EmployeeModels = Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Services;
using Win11DesktopApp.Views;

namespace Win11DesktopApp.ViewModels
{
    public class CarouselDocItem : ViewModelBase
    {
        public string Key { get; set; } = "";
        public string Label { get; set; } = "";

        private string _imagePath = "";
        public string ImagePath
        {
            get => _imagePath;
            set => SetProperty(ref _imagePath, value);
        }

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
    }

    public partial class AddEmployeeWizardViewModel : ViewModelBase
    {
        private readonly EmployeeService _employeeService;
        private readonly GeminiApiService _geminiApiService;
        private readonly ActivityLogService _activityLogService;
        private readonly AppStatisticsService _appStatisticsService;
        private readonly SyncEventService _syncEventService;
        private readonly SharedOperationLockService? _sharedOperationLockService;
        private readonly EmployerCompany _company;
        private readonly string _tempFolder;
        private CancellationTokenSource _cts = new();

        public event Action? RequestClose;
        public event Action? CropSourceChanged;

        private int _stepIndex;
        public int StepIndex
        {
            get => _stepIndex;
            set
            {
                if (SetProperty(ref _stepIndex, value))
                {
                    OnPropertyChanged(nameof(CurrentStepDisplay));
                    OnPropertyChanged(nameof(IsLastStep));
                    RefreshCarousel();
                    AutoSelectCarouselForStep(value);
                    OnPropertyChanged(nameof(CarouselPreviewPath));
                }
            }
        }

        public int CurrentStepDisplay => ActiveSteps.IndexOf(StepIndex) + 1;
        public bool IsLastStep => ActiveSteps.IndexOf(StepIndex) == ActiveSteps.Count - 1;

        public EmployeeModels.EmployeeData Data { get; } = new EmployeeModels.EmployeeData();

        public bool HasBankAccountData
        {
            get => Data.HasBankAccountData;
            set
            {
                if (Data.HasBankAccountData == value)
                    return;

                Data.HasBankAccountData = value;
                OnPropertyChanged(nameof(HasBankAccountData));
                OnPropertyChanged(nameof(ShowBankAccountSection));
            }
        }

        public bool ShowBankAccountSection => HasBankAccountData;

        public string RodneCislo
        {
            get => Data.RodneCislo;
            set
            {
                var normalized = value ?? string.Empty;
                if (Data.RodneCislo == normalized)
                    return;

                Data.RodneCislo = normalized;
                Data.HasRodneCisloData = !string.IsNullOrWhiteSpace(normalized);
                OnPropertyChanged(nameof(RodneCislo));
            }
        }

        public string BankAccountNumber
        {
            get => Data.BankAccountNumber;
            set
            {
                var normalized = value ?? string.Empty;
                if (Data.BankAccountNumber == normalized)
                    return;

                Data.BankAccountNumber = normalized;
                OnPropertyChanged(nameof(BankAccountNumber));
                TryAutofillBankName(normalized);
            }
        }

        public string BankName
        {
            get => Data.BankName;
            set
            {
                var normalized = value ?? string.Empty;
                if (Data.BankName == normalized)
                    return;

                Data.BankName = normalized;
                OnPropertyChanged(nameof(BankName));
            }
        }

        public ObservableCollection<WorkAddress> CompanyAddresses { get; }
        public ObservableCollection<Position> CompanyPositions { get; }
        public ObservableCollection<InsuranceCompanyOption> InsuranceCompanies { get; } =
            new ObservableCollection<InsuranceCompanyOption>(InsuranceCompanyCatalog.All);

        private WorkAddress? _selectedWorkAddress;
        public WorkAddress? SelectedWorkAddress
        {
            get => _selectedWorkAddress;
            set => SetProperty(ref _selectedWorkAddress, value);
        }

        private InsuranceCompanyOption? _selectedInsuranceCompany;
        public InsuranceCompanyOption? SelectedInsuranceCompany
        {
            get => _selectedInsuranceCompany;
            set
            {
                if (SetProperty(ref _selectedInsuranceCompany, value) && value != null)
                {
                    Data.InsuranceCompanyShort = value.ShortName;
                    Data.InsuranceCompanyFull = value.FullName;
                    OnPropertyChanged(nameof(InsuranceCompanyFullDisplay));
                    OnPropertyChanged(nameof(Data));
                }
            }
        }

        public string InsuranceCompanyFullDisplay => SelectedInsuranceCompany?.DisplayName
            ?? (string.IsNullOrWhiteSpace(Data.InsuranceCompanyFull) ? string.Empty : Data.InsuranceCompanyFull);

        private Position? _selectedPosition;
        public Position? SelectedPosition
        {
            get => _selectedPosition;
            set => SetProperty(ref _selectedPosition, value);
        }

        private string _contractType = "HPP";
        public string ContractType
        {
            get => _contractType;
            set => SetProperty(ref _contractType, value);
        }

        // ===== Document checkboxes =====
        private bool _hasVisa = true;
        public bool HasVisa
        {
            get => _hasVisa;
            set { if (SetProperty(ref _hasVisa, value)) OnDocOptionsChanged(); }
        }

        private bool _hasInsurance = true;
        public bool HasInsurance
        {
            get => _hasInsurance;
            set { if (SetProperty(ref _hasInsurance, value)) OnDocOptionsChanged(); }
        }

        private bool _hasWorkPermit;
        public bool HasWorkPermit
        {
            get => _hasWorkPermit;
            set { if (SetProperty(ref _hasWorkPermit, value)) OnDocOptionsChanged(); }
        }

        private bool _hasPassportPage2;
        public bool HasPassportPage2
        {
            get => _hasPassportPage2;
            set { if (SetProperty(ref _hasPassportPage2, value)) OnDocOptionsChanged(); }
        }

        private bool _hasVisaPage2;
        public bool HasVisaPage2
        {
            get => _hasVisaPage2;
            set { if (SetProperty(ref _hasVisaPage2, value)) OnDocOptionsChanged(); }
        }

        private string _visaDocType = "visa_sticker";
        public string VisaDocType
        {
            get => _visaDocType;
            set
            {
                if (SetProperty(ref _visaDocType, value))
                {
                    Data.VisaDocType = value;
                    OnPropertyChanged(nameof(IsVisaIdCard));
                    OnPropertyChanged(nameof(ShowVisaPage2Upload));
                    OnDocOptionsChanged();
                }
            }
        }

        public bool IsVisaIdCard => _visaDocType == "id_card";
        public bool ShowVisaPage2Upload => _hasVisa && _visaDocType == "id_card" && _hasVisaPage2;
        public bool ShowVisaDocTypeSelector => _hasVisa;
        public bool CanToggleVisaPage2 => _hasVisa && _visaDocType == "id_card";

        private void OnDocOptionsChanged()
        {
            Data.EmployeeType = EmployeeType;
            UpdateCropTargets();
            OnPropertyChanged(nameof(EmployeeType));
            OnPropertyChanged(nameof(IsWorkPermitType));
            OnPropertyChanged(nameof(IsPassportOnlyType));
            OnPropertyChanged(nameof(ShowVisaUpload));
            OnPropertyChanged(nameof(ShowWorkPermitUpload));
            OnPropertyChanged(nameof(ShowPassportUpload));
            OnPropertyChanged(nameof(ShowPassportPage2Upload));
            OnPropertyChanged(nameof(ShowIdCardFallbackFields));
            OnPropertyChanged(nameof(ShowInsuranceUpload));
            OnPropertyChanged(nameof(ShowEuDocTypeSelector));
            OnPropertyChanged(nameof(ShowVisaDocTypeSelector));
            OnPropertyChanged(nameof(ShowVisaPage2Upload));
            OnPropertyChanged(nameof(CanToggleVisaPage2));
            OnPropertyChanged(nameof(IsVisaIdCard));
            OnPropertyChanged(nameof(ActiveSteps));
            OnPropertyChanged(nameof(TotalSteps));
            OnPropertyChanged(nameof(IsLastStep));
            OnPropertyChanged(nameof(PersonalDocPreviewPath));
            OnPropertyChanged(nameof(ShowSecondaryVisaTypeField));
        }

        public string EmployeeType
        {
            get
            {
                if (_hasVisa && _hasWorkPermit) return "work_permit";
                if (_hasVisa) return "visa";
                if (_hasInsurance) return "eu_citizen";
                return "passport_only";
            }
        }

        public bool IsWorkPermitType => EmployeeType == "work_permit";
        public bool IsPassportOnlyType => EmployeeType == "passport_only";

        private string _euDocumentType = "passport";
        private bool _visaWasOnBeforeIdCard = true;

        public string EuDocumentType
        {
            get => _euDocumentType;
            set
            {
                var wasIdCard = _euDocumentType == "id_card";
                if (SetProperty(ref _euDocumentType, value))
                {
                    Data.EuDocumentType = value;
                    if (value == "id_card")
                    {
                        _visaWasOnBeforeIdCard = _hasVisa;
                        if (_hasVisa)
                            HasVisa = false;
                    }
                    else if (wasIdCard && _visaWasOnBeforeIdCard)
                    {
                        HasVisa = true;
                    }
                    OnPropertyChanged(nameof(IsEuIdCard));
                    OnPropertyChanged(nameof(IsEuPassport));
                    OnPropertyChanged(nameof(ShowPassportPage2Upload));
                    OnPropertyChanged(nameof(ShowIdCardFallbackFields));
                    OnPropertyChanged(nameof(ActiveSteps));
                    OnPropertyChanged(nameof(TotalSteps));
                    OnPropertyChanged(nameof(IsLastStep));
                    OnPropertyChanged(nameof(PrimaryDocument1Label));
                    OnPropertyChanged(nameof(PrimaryDocument2Label));
                    OnPropertyChanged(nameof(PrimaryDocumentStepTitle));
                    OnPropertyChanged(nameof(SecondaryDocumentStepTitle));
                    OnPropertyChanged(nameof(SecondaryDocumentStepHint));
                    OnPropertyChanged(nameof(SecondaryStepVisaNumberLabel));
                    OnPropertyChanged(nameof(SecondaryStepVisaAuthorityLabel));
                    OnPropertyChanged(nameof(SecondaryStepVisaExpiryLabel));
                    OnPropertyChanged(nameof(ShowSecondaryVisaTypeField));
                    RefreshCarousel();
                    UpdateCropTargets();
                }
            }
        }

        public bool IsEuPassport => _euDocumentType == "passport";
        public bool IsEuIdCard => _euDocumentType == "id_card";
        public bool IsSingleSideIdCardWithInsuranceScenario =>
            IsEuIdCard && !ShowPassportPage2Upload && HasInsurance && !HasVisa;
        public bool ShowIdCardFallbackFields => IsSingleSideIdCardWithInsuranceScenario;
        public bool ShowEuDocTypeSelector => !_hasVisa;
        public string PrimaryDocument1Label => IsEuIdCard ? Res("WizardIdCard1") : Res("WizardPassport1");
        public string PrimaryDocument2Label => IsEuIdCard ? Res("WizardIdCard2") : Res("WizardPassport2");
        public string PrimaryDocumentStepTitle => IsEuIdCard ? Res("StepIdCardData") : Res("StepPassportData");
        public string SecondaryDocumentStepTitle => IsEuIdCard ? Res("StepIdCardPage2Data") : Res("StepPassportPage2Data");
        public string SecondaryDocumentStepHint => IsEuIdCard ? Res("StepIdCardPage2Hint") : Res("StepPassportPage2Hint");
        public string SecondaryStepVisaNumberLabel => IsEuIdCard
            ? $"{Res("WizVisaNum")} ({Res("WizIdCardNumberHint")})"
            : Res("WizVisaNum");
        public string SecondaryStepVisaAuthorityLabel => IsEuIdCard
            ? $"{Res("WizVisaAuthority")} ({Res("WizIdCardAuthorityHint")})"
            : Res("WizVisaAuthority");
        public string SecondaryStepVisaExpiryLabel => IsEuIdCard
            ? $"{Res("WizVisaExpiry")} ({Res("WizIdCardExpiryHint")})"
            : Res("WizVisaExpiry");
        public bool ShowSecondaryVisaTypeField =>
            !IsEuIdCard && !string.Equals(EmployeeType, "eu_citizen", StringComparison.OrdinalIgnoreCase);

        public bool IsGenderMale
        {
            get => Data.Gender == "male";
            set { if (value) { Data.Gender = "male"; OnPropertyChanged(nameof(IsGenderMale)); OnPropertyChanged(nameof(IsGenderFemale)); } }
        }

        public bool IsGenderFemale
        {
            get => Data.Gender == "female";
            set { if (value) { Data.Gender = "female"; OnPropertyChanged(nameof(IsGenderMale)); OnPropertyChanged(nameof(IsGenderFemale)); } }
        }

        private void TryAutofillBankName(string accountNumber)
        {
            if (string.IsNullOrWhiteSpace(accountNumber))
            {
                if (!string.IsNullOrEmpty(Data.BankName))
                {
                    Data.BankName = string.Empty;
                    OnPropertyChanged(nameof(BankName));
                }

                return;
            }

            if (CzechBankAccountResolver.TryResolveBankName(accountNumber, out var resolvedBankName))
            {
                if (!string.Equals(Data.BankName, resolvedBankName, StringComparison.Ordinal))
                {
                    Data.BankName = resolvedBankName;
                    OnPropertyChanged(nameof(BankName));
                }

                return;
            }

            if (!string.IsNullOrEmpty(CzechBankAccountResolver.ExtractBankCode(accountNumber)) && !string.IsNullOrEmpty(Data.BankName))
            {
                Data.BankName = string.Empty;
                OnPropertyChanged(nameof(BankName));
            }
        }

        public bool ShowPassportUpload => true;
        public bool ShowPassportPage2Upload => _hasPassportPage2;
        public bool ShowVisaUpload => _hasVisa;
        public bool ShowWorkPermitUpload => _hasWorkPermit;
        public bool ShowInsuranceUpload => _hasInsurance;

        public string PersonalDocPreviewPath => PassportPreviewPath;

        // ===== Active steps based on document checkboxes =====
        public List<int> ActiveSteps
        {
            get
            {
                var steps = new List<int> { 0, 1, 2 };

                if (_hasPassportPage2)
                    steps.Add(8);

                if (_hasVisa)
                    steps.Add(4);

                if (_hasInsurance)
                    steps.Add(3);

                if (_hasWorkPermit)
                    steps.Add(7);

                steps.Add(5);
                steps.Add(6);
                return steps;
            }
        }

        public int TotalSteps => ActiveSteps.Count;

        // ===== Documents =====
        public EmployeeModels.EmployeeDocumentTemp PassportDoc { get; private set; } = new EmployeeModels.EmployeeDocumentTemp();
        public EmployeeModels.EmployeeDocumentTemp VisaDoc { get; private set; } = new EmployeeModels.EmployeeDocumentTemp();
        public EmployeeModels.EmployeeDocumentTemp InsuranceDoc { get; private set; } = new EmployeeModels.EmployeeDocumentTemp();
        public EmployeeModels.EmployeeDocumentTemp PassportPage2Doc { get; private set; } = new EmployeeModels.EmployeeDocumentTemp();
        public EmployeeModels.EmployeeDocumentTemp VisaPage2Doc { get; private set; } = new EmployeeModels.EmployeeDocumentTemp();
        public EmployeeModels.EmployeeDocumentTemp WorkPermitDoc { get; private set; } = new EmployeeModels.EmployeeDocumentTemp();

        private string _passportPreviewPath = string.Empty;
        public string PassportPreviewPath
        {
            get => _passportPreviewPath;
            set
            {
                if (SetProperty(ref _passportPreviewPath, value))
                    OnPropertyChanged(nameof(PersonalDocPreviewPath));
            }
        }

        private string _visaPreviewPath = string.Empty;
        public string VisaPreviewPath
        {
            get => _visaPreviewPath;
            set => SetProperty(ref _visaPreviewPath, value);
        }

        private string _insurancePreviewPath = string.Empty;
        public string InsurancePreviewPath
        {
            get => _insurancePreviewPath;
            set => SetProperty(ref _insurancePreviewPath, value);
        }

        private string _passportPage2PreviewPath = string.Empty;
        public string PassportPage2PreviewPath
        {
            get => _passportPage2PreviewPath;
            set => SetProperty(ref _passportPage2PreviewPath, value);
        }

        private string _visaPage2PreviewPath = string.Empty;
        public string VisaPage2PreviewPath
        {
            get => _visaPage2PreviewPath;
            set => SetProperty(ref _visaPage2PreviewPath, value);
        }

        private string _workPermitPreviewPath = string.Empty;
        public string WorkPermitPreviewPath
        {
            get => _workPermitPreviewPath;
            set => SetProperty(ref _workPermitPreviewPath, value);
        }

        public ObservableCollection<string> WorkPermitPagePreviews { get; } = new ObservableCollection<string>();

        // ===== Document Carousel =====
        public ObservableCollection<CarouselDocItem> CarouselItems { get; } = new ObservableCollection<CarouselDocItem>();

        private int _selectedCarouselIndex = -1;
        public int SelectedCarouselIndex
        {
            get => _selectedCarouselIndex;
            set
            {
                if (value < 0 || value >= CarouselItems.Count) return;
                if (SetProperty(ref _selectedCarouselIndex, value))
                {
                    for (int i = 0; i < CarouselItems.Count; i++)
                        CarouselItems[i].IsSelected = i == value;
                    OnPropertyChanged(nameof(CarouselPreviewPath));
                    OnPropertyChanged(nameof(HasCarouselItems));
                }
            }
        }

        public string CarouselPreviewPath =>
            _selectedCarouselIndex >= 0 && _selectedCarouselIndex < CarouselItems.Count
                ? CarouselItems[_selectedCarouselIndex].ImagePath
                : string.Empty;

        private DocPreviewState _carouselPreviewState = DocPreviewState.Empty;
        public DocPreviewState CarouselPreviewState
        {
            get => _carouselPreviewState;
            set => SetProperty(ref _carouselPreviewState, value);
        }

        public bool HasCarouselItems => CarouselItems.Count > 1;

        public ICommand CarouselPrevCommand { get; }
        public ICommand CarouselNextCommand { get; }
        public ICommand SelectCarouselTabCommand { get; }

        private void RefreshCarousel()
        {
            var previousKey =
                _selectedCarouselIndex >= 0 && _selectedCarouselIndex < CarouselItems.Count
                    ? CarouselItems[_selectedCarouselIndex].Key
                    : null;

            CarouselItems.Clear();

            if (!string.IsNullOrEmpty(PassportPreviewPath))
                CarouselItems.Add(new CarouselDocItem { Key = "passport", Label = GetPrimaryCarouselLabel(), ImagePath = PassportPreviewPath });
            if (!string.IsNullOrEmpty(PassportPage2PreviewPath))
                CarouselItems.Add(new CarouselDocItem { Key = "passport2", Label = GetSecondaryCarouselLabel(), ImagePath = PassportPage2PreviewPath });
            if (!string.IsNullOrEmpty(VisaPreviewPath))
                CarouselItems.Add(new CarouselDocItem { Key = "visa", Label = Res("CarouselVisa"), ImagePath = VisaPreviewPath });
            if (!string.IsNullOrEmpty(VisaPage2PreviewPath))
                CarouselItems.Add(new CarouselDocItem { Key = "visa2", Label = Res("CarouselVisaPage2"), ImagePath = VisaPage2PreviewPath });
            if (!string.IsNullOrEmpty(InsurancePreviewPath))
                CarouselItems.Add(new CarouselDocItem { Key = "insurance", Label = Res("CarouselInsurance"), ImagePath = InsurancePreviewPath });
            if (!string.IsNullOrEmpty(WorkPermitPreviewPath))
                CarouselItems.Add(new CarouselDocItem { Key = "permit", Label = Res("CarouselPermit"), ImagePath = WorkPermitPreviewPath });

            var restoredIndex = -1;
            if (!string.IsNullOrEmpty(previousKey))
                restoredIndex = CarouselItems.ToList().FindIndex(x => x.Key == previousKey);

            if (restoredIndex >= 0)
                _selectedCarouselIndex = restoredIndex;
            else if (CarouselItems.Count > 0)
                _selectedCarouselIndex = 0;
            else
                _selectedCarouselIndex = -1;

            for (int i = 0; i < CarouselItems.Count; i++)
                CarouselItems[i].IsSelected = i == _selectedCarouselIndex;

            OnPropertyChanged(nameof(SelectedCarouselIndex));
            OnPropertyChanged(nameof(CarouselPreviewPath));
            OnPropertyChanged(nameof(HasCarouselItems));
            CarouselPreviewState = CarouselItems.Count > 0 ? DocPreviewState.Ready : DocPreviewState.Empty;
        }

        private bool AutoSelectCarouselForStep(int step)
        {
            string targetKey = step switch
            {
                2 => "passport",
                3 => "insurance",
                4 => ShowVisaPage2Upload ? "visa2" : "visa",
                7 => "permit",
                8 => "passport2",
                _ => ""
            };
            if (string.IsNullOrEmpty(targetKey)) return false;
            for (int i = 0; i < CarouselItems.Count; i++)
            {
                if (CarouselItems[i].Key == targetKey)
                {
                    SelectedCarouselIndex = i;
                    return true;
                }
            }
            return false;
        }

        private void CarouselPrev()
        {
            if (_selectedCarouselIndex > 0)
                SelectedCarouselIndex = _selectedCarouselIndex - 1;
        }

        private void CarouselNext()
        {
            if (_selectedCarouselIndex < CarouselItems.Count - 1)
                SelectedCarouselIndex = _selectedCarouselIndex + 1;
        }

        private void PickAddress(EmployeeModels.EmployeeAddress target)
        {
            var seed = string.Join(", ", new[]
            {
                string.Join(" ", new[] { target.Street, target.Number }.Where(part => !string.IsNullOrWhiteSpace(part))),
                target.City,
                target.Zip
            }.Where(part => !string.IsNullOrWhiteSpace(part)));

            var kind = ReferenceEquals(target, Data.AddressAbroad)
                ? AddressHistoryKind.Abroad
                : AddressHistoryKind.Local;
            var window = new AddressMapWindow(seed, kind);
            var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(item => item.IsActive)
                ?? Application.Current?.MainWindow;
            if (owner != null && owner.IsLoaded && owner != window)
                window.Owner = owner;

            if (window.ShowDialog() == true && window.SelectedAddress is { } picked)
            {
                target.Street = picked.Street;
                target.Number = picked.Number;
                target.City = picked.City;
                target.Zip = picked.Zip;
            }
        }

        private void OpenCurrentPreviewFile()
        {
            var path = GetCurrentDocumentOpenPath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                ToastService.Instance.Warning(Res("MsgUploadFirst"));
                return;
            }

            try
            {
                ServerExplorer.OpenFile(path);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AddEmployeeWizardViewModel.OpenCurrentPreviewFile", ex.Message);
                AppMessageBox.Show(Res("MsgOpenFileFail"), Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private string GetCurrentDocumentOpenPath()
        {
            var docKey = _selectedCarouselIndex >= 0 && _selectedCarouselIndex < CarouselItems.Count
                ? CarouselItems[_selectedCarouselIndex].Key
                : GetStepPreviewDocumentKey(StepIndex);

            return docKey switch
            {
                "passport" => GetDocumentSourcePath(PassportDoc),
                "passport2" => GetDocumentSourcePath(PassportPage2Doc),
                "visa" => GetDocumentSourcePath(VisaDoc),
                "visa2" => GetDocumentSourcePath(VisaPage2Doc),
                "insurance" => GetDocumentSourcePath(InsuranceDoc),
                "permit" => GetDocumentSourcePath(WorkPermitDoc),
                _ => string.Empty
            };
        }

        private static string GetDocumentSourcePath(EmployeeModels.EmployeeDocumentTemp? temp)
        {
            if (temp == null)
                return string.Empty;

            return temp.IsPdf ? temp.PdfPath : temp.ImagePath;
        }

        private static string GetStepPreviewDocumentKey(int step)
        {
            return step switch
            {
                2 => "passport",
                3 => "insurance",
                4 => "visa",
                7 => "permit",
                8 => "passport2",
                _ => string.Empty
            };
        }

        private string _workPermitFileName = string.Empty;
        public string WorkPermitFileName
        {
            get => _workPermitFileName;
            set => SetProperty(ref _workPermitFileName, value);
        }

        private string _croppedPhotoPath = string.Empty;
        public string CroppedPhotoPath
        {
            get => _croppedPhotoPath;
            set => SetProperty(ref _croppedPhotoPath, value);
        }

        private Int32Rect _cropRect = new Int32Rect(0, 0, 200, 200);
        public Int32Rect CropRect
        {
            get => _cropRect;
            set => SetProperty(ref _cropRect, value);
        }

        // ===== Crop document selector =====
        public ObservableCollection<string> CropTargets { get; } = new ObservableCollection<string>
        {
            Res("CropPassport"), Res("CropVisa"), Res("CropInsurance"), Res("CropPhoto")
        };

        private string _selectedCropTarget = Res("CropPhoto");
        public string SelectedCropTarget
        {
            get => _selectedCropTarget;
            set
            {
                if (SetProperty(ref _selectedCropTarget, value))
                {
                    OnPropertyChanged(nameof(CurrentCropImagePath));
                    OnPropertyChanged(nameof(IsCropPhotoMode));
                    CropSourceChanged?.Invoke();
                }
            }
        }

        public bool IsCropPhotoMode => _selectedCropTarget == Res("CropPhoto");

        public string CurrentCropImagePath
        {
            get
            {
                if (_selectedCropTarget == Res("CropVisa")) return VisaPreviewPath;
                if (IsEuIdCard && _selectedCropTarget == GetSecondaryCropLabel()) return PassportPage2PreviewPath;
                if (_selectedCropTarget == Res("CropVisaPage2")) return VisaPage2PreviewPath;
                if (_selectedCropTarget == Res("CropInsurance")) return InsurancePreviewPath;
                if (_selectedCropTarget == GetSecondaryCropLabel()) return PassportPage2PreviewPath;
                if (_selectedCropTarget == Res("CropPhoto")) return PassportPreviewPath;
                if (_selectedCropTarget == Res("CropPermit")) return WorkPermitPreviewPath;
                return PassportPreviewPath;
            }
        }

        // ===== Aspect ratio =====
        private bool _keepAspectRatio;
        public bool KeepAspectRatio
        {
            get => _keepAspectRatio;
            set => SetProperty(ref _keepAspectRatio, value);
        }

        private double _cropAspectRatio = 1.0;
        public double CropAspectRatio
        {
            get => _cropAspectRatio;
            set => SetProperty(ref _cropAspectRatio, value);
        }

        // ===== Commands =====
        public ICommand NextCommand { get; }
        public ICommand BackCommand { get; }
        public ICommand CancelCommand { get; }
        public ICommand SaveCommand { get; }

        public ICommand UploadPassportCommand { get; }
        public ICommand UploadVisaCommand { get; }
        public ICommand UploadInsuranceCommand { get; }
        public ICommand UploadPassportPage2Command { get; }
        public ICommand UploadVisaPage2Command { get; }
        public ICommand UploadWorkPermitCommand { get; }
        public ICommand SetVisaDocTypeCommand { get; }
        public ICommand ApplyCropCommand { get; }
        public ICommand RotateLeftCommand { get; }
        public ICommand RotateRightCommand { get; }
        public ICommand EnhanceDocumentCommand { get; }
        public ICommand SetEuDocTypeCommand { get; }
        public ICommand AIScanDocumentCommand { get; }
        public ICommand OpenCurrentPreviewFileCommand { get; }
        public ICommand PickLocalAddressCommand { get; }
        public ICommand PickAbroadAddressCommand { get; }

        private bool _isAIScanning;
        public bool IsAIScanning
        {
            get => _isAIScanning;
            set => SetProperty(ref _isAIScanning, value);
        }

        private string _aiScanStatus = "";
        public string AIScanStatus
        {
            get => _aiScanStatus;
            set => SetProperty(ref _aiScanStatus, value);
        }

        public AddEmployeeWizardViewModel(
            EmployerCompany company,
            EmployeeService? employeeService = null,
            GeminiApiService? geminiApiService = null,
            ActivityLogService? activityLogService = null,
            AppStatisticsService? appStatisticsService = null,
            SyncEventService? syncEventService = null,
            SharedOperationLockService? sharedOperationLockService = null,
            OtherWorkspaceEmployeeService? otherWorkspaceEmployeeService = null)
        {
            _company = company;
            _employeeService = employeeService ?? throw new InvalidOperationException("EmployeeService is not available");
            _geminiApiService = geminiApiService ?? throw new InvalidOperationException("GeminiApiService is not initialized.");
            _activityLogService = activityLogService ?? throw new InvalidOperationException("ActivityLogService is not initialized.");
            _appStatisticsService = appStatisticsService ?? throw new InvalidOperationException("AppStatisticsService is not initialized.");
            _syncEventService = syncEventService ?? throw new InvalidOperationException("SyncEventService is not initialized.");
            _sharedOperationLockService = sharedOperationLockService;
            _otherWorkspaceEmployeeService = otherWorkspaceEmployeeService;
            CanImportFromOtherWorkspace = otherWorkspaceEmployeeService?.GetOtherWorkspaces().Count > 0;
            _tempFolder = _employeeService.CreateTempFolder();
            Data.UniqueId = Guid.NewGuid().ToString();

            CompanyAddresses = company.Addresses;
            CompanyPositions = company.Positions;

            NextCommand = new RelayCommand(o => GoNext(), o => CanGoNext());
            BackCommand = new RelayCommand(o => GoBack(), o => CanGoBack());
            CancelCommand = new RelayCommand(o => TryClose());
            SaveCommand = new AsyncRelayCommand(_ => SaveEmployeeAsync());

            UploadPassportCommand = new RelayCommand(o => UploadDocument("passport"));
            UploadVisaCommand = new RelayCommand(o => UploadDocument("visa"));
            UploadInsuranceCommand = new RelayCommand(o => UploadDocument("insurance"));
            UploadPassportPage2Command = new RelayCommand(o => UploadDocument("passport_page2"));
            UploadVisaPage2Command = new RelayCommand(o => UploadDocument("visa_page2"));
            UploadWorkPermitCommand = new RelayCommand(o => UploadDocument("work_permit"));
            SetVisaDocTypeCommand = new RelayCommand(o => VisaDocType = o?.ToString() ?? "visa_sticker");
            ApplyCropCommand = new RelayCommand(o => ApplyCrop());
            RotateLeftCommand = new RelayCommand(o => RotateCurrentImage(-90));
            RotateRightCommand = new RelayCommand(o => RotateCurrentImage(90));
            EnhanceDocumentCommand = new RelayCommand(o => EnhanceCurrentDocument(), o => !IsCropPhotoMode);
            SetEuDocTypeCommand = new RelayCommand(o => EuDocumentType = o?.ToString() ?? "passport");
            AIScanDocumentCommand = new AsyncRelayCommand(_ => AIScanCurrentStepAsync(),
                _ => !_isAIScanning && _geminiApiService.IsConfigured);
            ImportFromOtherWorkspaceCommand = new AsyncRelayCommand(_ => ImportFromOtherWorkspaceAsync(), _ => !_isAIScanning);
            OpenCurrentPreviewFileCommand = new RelayCommand(_ => OpenCurrentPreviewFile());
            PickLocalAddressCommand = new RelayCommand(_ => PickAddress(Data.AddressLocal));
            PickAbroadAddressCommand = new RelayCommand(_ => PickAddress(Data.AddressAbroad));
            CarouselPrevCommand = new RelayCommand(o => CarouselPrev(), o => _selectedCarouselIndex > 0);
            CarouselNextCommand = new RelayCommand(o => CarouselNext(), o => _selectedCarouselIndex < CarouselItems.Count - 1);
            SelectCarouselTabCommand = new RelayCommand(o =>
            {
                if (o is CarouselDocItem item)
                {
                    var idx = CarouselItems.IndexOf(item);
                    if (idx >= 0) SelectedCarouselIndex = idx;
                }
                else if (o is int idx2) SelectedCarouselIndex = idx2;
                else if (o is string s && int.TryParse(s, out var i)) SelectedCarouselIndex = i;
            });

            SyncInsuranceCompanySelection();
        }

        // ===== Step Navigation =====
        private void GoNext()
        {
            var steps = ActiveSteps;
            int currentIdx = steps.IndexOf(StepIndex);
            if (currentIdx >= 0 && currentIdx < steps.Count - 1)
                StepIndex = steps[currentIdx + 1];
        }

        private bool CanGoNext()
        {
            var steps = ActiveSteps;
            int currentIdx = steps.IndexOf(StepIndex);
            return currentIdx >= 0 && currentIdx < steps.Count - 1;
        }

        private void GoBack()
        {
            var steps = ActiveSteps;
            int currentIdx = steps.IndexOf(StepIndex);
            if (currentIdx > 0)
                StepIndex = steps[currentIdx - 1];
        }

        private bool CanGoBack()
        {
            var steps = ActiveSteps;
            int currentIdx = steps.IndexOf(StepIndex);
            return currentIdx > 0;
        }

        private void UpdateCropTargets()
        {
            CropTargets.Clear();
            CropTargets.Add(GetPrimaryCropLabel());

            if (ShowPassportPage2Upload) CropTargets.Add(GetSecondaryCropLabel());
            if (ShowVisaUpload) CropTargets.Add(Res("CropVisa"));
            if (ShowVisaPage2Upload) CropTargets.Add(Res("CropVisaPage2"));
            if (ShowInsuranceUpload) CropTargets.Add(Res("CropInsurance"));
            if (ShowWorkPermitUpload) CropTargets.Add(Res("CropPermit"));
            CropTargets.Add(Res("CropPhoto"));

            SelectedCropTarget = Res("CropPhoto");
        }

        private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
            { ".jpg", ".jpeg", ".png", ".heic", ".pdf" };

        private bool TryNormalizeUploadedFilePath(string filePath, string type, out string normalizedPath)
        {
            normalizedPath = string.Empty;
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            try
            {
                normalizedPath = Path.GetFullPath(filePath);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AddEmployeeWizardViewModel.UploadDocument",
                    $"Invalid path for '{type}': {ex.Message}");
                AppMessageBox.Show(string.Format(Res("MsgOpenFileError"), ex.Message),
                    Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            if (!File.Exists(normalizedPath))
            {
                LoggingService.LogWarning("AddEmployeeWizardViewModel.UploadDocument",
                    $"Source file not found for '{type}': {normalizedPath}");
                AppMessageBox.Show(Res("MsgFileNotFound"), Res("TitleWarning"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            try
            {
                if (new FileInfo(normalizedPath).Length <= 0)
                {
                    LoggingService.LogWarning("AddEmployeeWizardViewModel.UploadDocument",
                        $"Source file is empty for '{type}': {normalizedPath}");
                    AppMessageBox.Show(Res("MsgOpenFileFail"), Res("TitleError"),
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AddEmployeeWizardViewModel.UploadDocument",
                    $"Cannot inspect source file for '{type}': {ex.Message}");
                AppMessageBox.Show(string.Format(Res("MsgOpenFileError"), ex.Message),
                    Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            return true;
        }

        private static void EnsurePreparedDocumentReady(EmployeeModels.EmployeeDocumentTemp temp, string type)
        {
            var preparedPath = temp.IsPdf ? temp.PdfPath : temp.ImagePath;
            if (string.IsNullOrWhiteSpace(preparedPath) || !File.Exists(preparedPath))
            {
                LoggingService.LogWarning("AddEmployeeWizardViewModel.ProcessUploadedFile",
                    $"Prepared temp file is missing for '{type}'.");
                throw new IOException("Could not open file.");
            }

            if (new FileInfo(preparedPath).Length <= 0)
            {
                LoggingService.LogWarning("AddEmployeeWizardViewModel.ProcessUploadedFile",
                    $"Prepared temp file is empty for '{type}': {preparedPath}");
                throw new IOException("Could not open file.");
            }
        }

        private static string FormatAiServiceMessage(string response)
        {
            if (GeminiApiService.IsTimeoutResponse(response))
                return Res("AIChatTimeout");

            if (GeminiApiService.IsNetworkErrorResponse(response))
                return Res("AIChatNetworkError");

            return response;
        }

        public void UploadDocumentFromPath(string filePath, string type)
        {
            if (string.IsNullOrEmpty(filePath)) return;
            if (!TryNormalizeUploadedFilePath(filePath, type, out var normalizedPath))
                return;

            var ext = Path.GetExtension(normalizedPath);
            if (!AllowedExtensions.Contains(ext))
            {
                AppMessageBox.Show(Res("DragDropInvalidFormat"), Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ProcessUploadedFile(normalizedPath, type);
        }

        private void UploadDocument(string type)
        {
            var dialog = new OpenFileDialog();
            dialog.Filter = "Documents|*.jpg;*.jpeg;*.png;*.heic;*.pdf";
            if (dialog.ShowDialog() != true) return;
            if (!TryNormalizeUploadedFilePath(dialog.FileName, type, out var normalizedPath))
                return;

            ProcessUploadedFile(normalizedPath, type);
        }

        private string BuildPdfFirstPagePreview(EmployeeModels.EmployeeDocumentTemp temp, string baseName, string filePath)
        {
            if (!temp.IsPdf)
                return temp.ImagePath;

            var pages = _employeeService.RenderPdfPages(temp.PdfPath, _tempFolder, baseName, maxPages: 1);
            if (pages.Count == 0)
            {
                LoggingService.LogWarning("AddEmployeeWizardViewModel.ProcessUploadedFile",
                    $"PDF preview generation returned no pages for '{filePath}'.");
                throw new IOException("Could not open file.");
            }

            return pages[0];
        }

        private void ProcessUploadedFile(string filePath, string type)
        {
            try
            {
                var temp = _employeeService.PrepareTempDocument(filePath, _tempFolder, type);
                EnsurePreparedDocumentReady(temp, type);
                CarouselPreviewState = temp.IsPdf ? DocPreviewState.Loading : DocPreviewState.Ready;
                switch (type)
                {
                    case "passport":
                        PassportDoc = temp;
                        PassportPreviewPath = BuildPdfFirstPagePreview(temp, "pass_preview", filePath);
                        OnPropertyChanged(nameof(PassportDoc));
                        break;
                    case "visa":
                        VisaDoc = temp;
                        VisaPreviewPath = BuildPdfFirstPagePreview(temp, "visa_preview", filePath);
                        OnPropertyChanged(nameof(VisaDoc));
                        break;
                    case "insurance":
                        InsuranceDoc = temp;
                        InsurancePreviewPath = BuildPdfFirstPagePreview(temp, "ins_preview", filePath);
                        OnPropertyChanged(nameof(InsuranceDoc));
                        break;
                    case "passport_page2":
                        PassportPage2Doc = temp;
                        PassportPage2PreviewPath = BuildPdfFirstPagePreview(temp, "pass2_preview", filePath);
                        OnPropertyChanged(nameof(PassportPage2Doc));
                        break;
                    case "visa_page2":
                        VisaPage2Doc = temp;
                        VisaPage2PreviewPath = BuildPdfFirstPagePreview(temp, "visa2_preview", filePath);
                        OnPropertyChanged(nameof(VisaPage2Doc));
                        break;
                    case "work_permit":
                        WorkPermitDoc = temp;
                        WorkPermitPagePreviews.Clear();
                        if (temp.IsPdf)
                        {
                            WorkPermitFileName = Path.GetFileName(filePath);
                            var pages = _employeeService.RenderPdfPages(temp.PdfPath, _tempFolder, "wp_preview");
                            if (pages.Count == 0)
                            {
                                LoggingService.LogWarning("AddEmployeeWizardViewModel.ProcessUploadedFile",
                                    $"PDF preview generation returned no pages for '{filePath}'.");
                                throw new IOException("Could not open file.");
                            }
                            foreach (var p in pages)
                                WorkPermitPagePreviews.Add(p);
                            WorkPermitPreviewPath = pages.Count > 0 ? pages[0] : string.Empty;
                        }
                        else
                        {
                            WorkPermitFileName = string.Empty;
                            WorkPermitPreviewPath = temp.ImagePath;
                        }
                        OnPropertyChanged(nameof(WorkPermitDoc));
                        break;
                }

                Converters.ImagePathConverter.InvalidateCache();
                OnPropertyChanged(nameof(CurrentCropImagePath));
                RefreshCarousel();
                CarouselPreviewState = DocPreviewState.Ready;
                CropSourceChanged?.Invoke();
            }
            catch (Exception ex)
            {
                CarouselPreviewState = DocPreviewState.Error;
                ShowDocumentProcessingError("Не вдалося оновити документ.", ex);
            }
        }

        private void RotateCurrentImage(int angle)
        {
            var sourcePath = CurrentCropImagePath;
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            {
                LoggingService.LogWarning("AddEmployeeWizardViewModel.RotateCurrentImage",
                    $"Image not found for rotate: {sourcePath}");
                AppMessageBox.Show(Res("MsgNoImageRotate"), Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                var rotatedPath = System.IO.Path.Combine(_tempFolder, $"rotated_{Guid.NewGuid():N}.jpg");
                _employeeService.RotateImage(sourcePath, angle, rotatedPath);

                if (_selectedCropTarget == Res("CropVisa"))
                {
                    VisaPreviewPath = rotatedPath;
                    if (VisaDoc != null) VisaDoc.ImagePath = rotatedPath;
                }
                else if (_selectedCropTarget == Res("CropInsurance"))
                {
                    InsurancePreviewPath = rotatedPath;
                    if (InsuranceDoc != null) InsuranceDoc.ImagePath = rotatedPath;
                }
                else if (_selectedCropTarget == Res("CropPermit"))
                {
                    WorkPermitPreviewPath = rotatedPath;
                    if (WorkPermitDoc != null) WorkPermitDoc.ImagePath = rotatedPath;
                }
                else if (_selectedCropTarget == GetSecondaryCropLabel())
                {
                    PassportPage2PreviewPath = rotatedPath;
                    if (PassportPage2Doc != null) PassportPage2Doc.ImagePath = rotatedPath;
                }
                else if (_selectedCropTarget == Res("CropVisaPage2"))
                {
                    VisaPage2PreviewPath = rotatedPath;
                    if (VisaPage2Doc != null) VisaPage2Doc.ImagePath = rotatedPath;
                }
                else
                {
                    PassportPreviewPath = rotatedPath;
                    if (PassportDoc != null) PassportDoc.ImagePath = rotatedPath;
                }

                Converters.ImagePathConverter.InvalidateCache(sourcePath);
                Converters.ImagePathConverter.InvalidateCache(rotatedPath);
                OnPropertyChanged(nameof(CurrentCropImagePath));
                if (_selectedCarouselIndex >= 0 && _selectedCarouselIndex < CarouselItems.Count)
                    CarouselItems[_selectedCarouselIndex].ImagePath = rotatedPath;
                OnPropertyChanged(nameof(CarouselPreviewPath));
                CropSourceChanged?.Invoke();
            }
            catch (Exception ex)
            {
                ShowDocumentProcessingError("Не вдалося повернути зображення.", ex);
            }
        }

        /// <summary>
        /// Shows a newly cropped photo. Every crop goes to its own file, so the preview always
        /// refreshes and the person can crop again; the previous temporary crop is removed.
        /// </summary>
        private void ReplaceCroppedPhoto(string newPath)
        {
            var previous = CroppedPhotoPath;
            CroppedPhotoPath = newPath;
            if (string.IsNullOrEmpty(previous) || string.Equals(previous, newPath, StringComparison.OrdinalIgnoreCase)
                || !previous.StartsWith(_tempFolder, StringComparison.OrdinalIgnoreCase))
                return;
            try
            {
                if (File.Exists(previous))
                    File.Delete(previous);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("ReplaceCroppedPhoto", ex.Message);
            }
        }

        private void ApplyCrop()
        {
            if (_selectedCropTarget == Res("CropPhoto"))
            {
                var photoSource = PassportPreviewPath;
                if (string.IsNullOrEmpty(photoSource) || !File.Exists(photoSource))
                {
                    LoggingService.LogWarning("AddEmployeeWizardViewModel.ApplyCrop",
                        $"Photo source not available for crop: {photoSource}");
                    AppMessageBox.Show(Res("MsgDocNotLoaded"), Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                var dest = System.IO.Path.Combine(_tempFolder, $"employee_photo_{Guid.NewGuid():N}.jpg");
                try
                {
                    _employeeService.CreateCroppedPhoto(photoSource, CropRect, dest);
                    ReplaceCroppedPhoto(dest);
                }
                catch (Exception ex)
                {
                    ShowDocumentProcessingError("Не вдалося застосувати обрізання.", ex);
                }
            }
            else
            {
                AppMessageBox.Show(Res("MsgCropHint"), Res("MsgHint"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void EnhanceCurrentDocument()
        {
            string currentPath;
            if (_selectedCropTarget == Res("CropVisa")) currentPath = VisaPreviewPath;
            else if (IsEuIdCard && _selectedCropTarget == GetSecondaryCropLabel()) currentPath = PassportPage2PreviewPath;
            else if (_selectedCropTarget == Res("CropVisaPage2")) currentPath = VisaPage2PreviewPath;
            else if (_selectedCropTarget == Res("CropInsurance")) currentPath = InsurancePreviewPath;
            else if (_selectedCropTarget == GetSecondaryCropLabel()) currentPath = PassportPage2PreviewPath;
            else if (_selectedCropTarget == Res("CropPermit")) currentPath = WorkPermitPreviewPath;
            else currentPath = PassportPreviewPath;

            if (string.IsNullOrEmpty(currentPath) || !File.Exists(currentPath))
            {
                AppMessageBox.Show(Res("MsgUploadFirst"), Res("MsgHint"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ImageEditorWindow editor;
            try
            {
                editor = new ImageEditorWindow(currentPath);
                if (editor.LoadFailed) return;
            }
            catch (Exception ex)
            {
                var fmt = Res("MsgEditorOpenError");
                AppMessageBox.Show(string.Format(fmt, ex.Message),
                    Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            editor.Owner = Application.Current.MainWindow;
            editor.ShowDialog();

            if (editor.Saved && !string.IsNullOrEmpty(editor.ResultPath) && File.Exists(editor.ResultPath))
            {
                var newPath = Path.Combine(_tempFolder, $"enh_{Guid.NewGuid():N}{Path.GetExtension(currentPath)}");
                try
                {
                    SafeFileService.CopyFile(editor.ResultPath, newPath);
                    SafeFileService.DeleteFile(editor.ResultPath);
                }
                catch (IOException)
                {
                    newPath = editor.ResultPath;
                }
                catch (UnauthorizedAccessException)
                {
                    newPath = editor.ResultPath;
                }

                if (_selectedCropTarget == Res("CropVisa"))
                {
                    VisaPreviewPath = newPath;
                    if (VisaDoc != null) VisaDoc.ImagePath = newPath;
                }
                else if (_selectedCropTarget == Res("CropInsurance"))
                {
                    InsurancePreviewPath = newPath;
                    if (InsuranceDoc != null) InsuranceDoc.ImagePath = newPath;
                }
                else if (_selectedCropTarget == Res("CropPermit"))
                {
                    WorkPermitPreviewPath = newPath;
                    if (WorkPermitDoc != null) WorkPermitDoc.ImagePath = newPath;
                }
                else if (_selectedCropTarget == GetSecondaryCropLabel())
                {
                    PassportPage2PreviewPath = newPath;
                    if (PassportPage2Doc != null) PassportPage2Doc.ImagePath = newPath;
                }
                else if (_selectedCropTarget == Res("CropVisaPage2"))
                {
                    VisaPage2PreviewPath = newPath;
                    if (VisaPage2Doc != null) VisaPage2Doc.ImagePath = newPath;
                }
                else
                {
                    PassportPreviewPath = newPath;
                    if (PassportDoc != null) PassportDoc.ImagePath = newPath;
                }

                Converters.ImagePathConverter.InvalidateCache(currentPath);
                Converters.ImagePathConverter.InvalidateCache(newPath);
                OnPropertyChanged(nameof(CurrentCropImagePath));
                CropSourceChanged?.Invoke();

                if (_selectedCarouselIndex >= 0 && _selectedCarouselIndex < CarouselItems.Count)
                    CarouselItems[_selectedCarouselIndex].ImagePath = newPath;
                OnPropertyChanged(nameof(CarouselPreviewPath));
            }
        }

        private async Task SaveEmployeeAsync()
        {
            if (!PolicyService.EnsureWriteAllowed("Зберегти працівника"))
                return;

            if (string.IsNullOrWhiteSpace(Data.FirstName) || string.IsNullOrWhiteSpace(Data.LastName))
            {
                ToastService.Instance.Warning(Res("MsgFillRequiredFields"));
                return;
            }

            if (!ConfirmCreateDespiteDuplicates(Data.FirstName, Data.LastName, Data.PassportNumber))
                return;

            using var addEmployeeLock = _sharedOperationLockService?.TryAcquire("add-employee", TimeSpan.FromSeconds(15));
            if (_sharedOperationLockService != null && addEmployeeLock == null)
            {
                ToastService.Instance.Warning(Res("PolicyAddEmployeeLocked"));
                return;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(Data.UniqueId))
                    Data.UniqueId = Guid.NewGuid().ToString();

                NormalizeInsuranceCompanyFields();
                Data.WorkAddressTag = SelectedWorkAddress != null
                    ? WorkAddressHelper.Format(SelectedWorkAddress)
                    : string.Empty;
                Data.PositionTag = SelectedPosition?.Title ?? string.Empty;
                Data.PositionNumber = SelectedPosition?.PositionNumber ?? string.Empty;
                Data.MonthlySalaryBrutto = SelectedPosition?.MonthlySalaryBrutto ?? 0;
                Data.HourlySalary = SelectedPosition?.HourlySalary ?? 0;
                Data.ContractType = ContractType;

                var folder = _employeeService.SaveEmployee(_company.Name, Data, PassportDoc, VisaDoc, InsuranceDoc, CroppedPhotoPath,
                    null, null, WorkPermitDoc, PassportPage2Doc, VisaPage2Doc);
                if (string.IsNullOrEmpty(folder))
                {
                    ToastService.Instance.Error(Res("MsgSaveEmployeeFail"));
                    return;
                }

                await _employeeService.AddHistoryEntry(folder, Data.UniqueId, new EmployeeModels.EmployeeHistoryEntry
                {
                    EventType = "Created",
                    Action = Res("HistoryActionCreation"),
                    Field = _company.Name,
                    Description = string.Format(Res("HistoryDescCreated"), $"{Data.FirstName} {Data.LastName}")
                });

                _activityLogService.Log("EmployeeAdded", "Employee", _company.Name,
                    $"{Data.FirstName} {Data.LastName}",
                    $"Додано працівника {Data.FirstName} {Data.LastName} до {_company.Name}",
                    employeeFolder: folder);
                _appStatisticsService.RecordEmployeeCreated();
                _syncEventService.PublishEmployeeCreated(_company.Name, Data.UniqueId, $"{Data.FirstName} {Data.LastName}");

                TelemetryService.TrackEvent("employee_added", new Dictionary<string, object>
                {
                    ["employee_name"] = $"{Data.FirstName} {Data.LastName}",
                    ["firm_name"] = _company.Name
                });

                ToastService.Instance.Success($"{Data.FirstName} {Data.LastName}");
                Close();
            }
            catch (Exception ex)
            {
                ErrorHandler.Report("SaveEmployee", ex, ErrorSeverity.Error);
                _employeeService.CleanupTempFolder(_tempFolder);
            }
        }

        private bool ConfirmCreateDespiteDuplicates(string firstName, string lastName, string? passportNumber)
        {
            IReadOnlyList<EmployeeModels.EmployeeDuplicateMatch> matches;
            try
            {
                matches = _employeeService.FindPossibleDuplicates(firstName, lastName, passportNumber);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AddEmployeeWizard.DuplicateCheck", ex.Message);
                return true;
            }

            if (matches == null || matches.Count == 0)
                return true;

            var hasPassportHit = matches.Any(m =>
                m.Kind is EmployeeModels.EmployeeDuplicateMatchKind.Passport or EmployeeModels.EmployeeDuplicateMatchKind.NameAndPassport);
            var introKey = hasPassportHit
                ? "MsgEmployeeDuplicatePassport"
                : "MsgEmployeeDuplicateName";
            var intro = Res(introKey);
            if (string.IsNullOrEmpty(intro))
            {
                intro = hasPassportHit
                    ? "An employee with this passport (or matching name and passport) already exists. Create anyway?"
                    : "An employee with the same first and last name already exists (possible namesake). Create anyway?";
            }

            var lineFmt = Res("MsgEmployeeDuplicateLine");
            if (string.IsNullOrEmpty(lineFmt))
                lineFmt = "• {0} — {1} ({2}){3}";

            var statusActive = Res("MsgEmployeeDuplicateStatusActive");
            if (string.IsNullOrEmpty(statusActive))
                statusActive = "Active";
            var statusArchived = Res("MsgEmployeeDuplicateStatusArchived");
            if (string.IsNullOrEmpty(statusArchived))
                statusArchived = "Archive";

            var lines = new StringBuilder();
            lines.AppendLine(intro);
            lines.AppendLine();
            foreach (var match in matches)
            {
                var status = match.IsArchived ? statusArchived : statusActive;
                var passportPart = string.IsNullOrEmpty(match.MaskedPassport)
                    ? string.Empty
                    : $" [{match.MaskedPassport}]";
                lines.AppendLine(string.Format(
                    CultureInfo.CurrentCulture,
                    lineFmt,
                    match.FullName,
                    string.IsNullOrWhiteSpace(match.FirmName) ? "—" : match.FirmName,
                    status,
                    passportPart));
            }

            var title = Res("TitleWarning");
            if (string.IsNullOrEmpty(title))
                title = "Warning";

            var result = AppMessageBox.Show(
                lines.ToString().TrimEnd(),
                title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            return result == MessageBoxResult.Yes;
        }

        internal bool HasUnsavedData()
        {
            if (StepIndex > 0) return true;
            if (!string.IsNullOrWhiteSpace(PassportPreviewPath) || !string.IsNullOrWhiteSpace(VisaPreviewPath) ||
                !string.IsNullOrWhiteSpace(InsurancePreviewPath) || !string.IsNullOrWhiteSpace(WorkPermitPreviewPath) ||
                !string.IsNullOrWhiteSpace(PassportPage2PreviewPath) || !string.IsNullOrWhiteSpace(VisaPage2PreviewPath)) return true;
            var d = Data;
            if (!string.IsNullOrWhiteSpace(d.FirstName) || !string.IsNullOrWhiteSpace(d.LastName) ||
                !string.IsNullOrWhiteSpace(d.BirthDate) || !string.IsNullOrWhiteSpace(d.RodneCislo) || !string.IsNullOrWhiteSpace(d.PassportNumber) ||
                !string.IsNullOrWhiteSpace(d.VisaNumber) || !string.IsNullOrWhiteSpace(d.StartDate) ||
                !string.IsNullOrWhiteSpace(d.Phone) || !string.IsNullOrWhiteSpace(d.Email)) return true;
            if (d.AddressLocal != null && (!string.IsNullOrWhiteSpace(d.AddressLocal.Street) || !string.IsNullOrWhiteSpace(d.AddressLocal.City))) return true;
            if (d.AddressAbroad != null && (!string.IsNullOrWhiteSpace(d.AddressAbroad.Street) || !string.IsNullOrWhiteSpace(d.AddressAbroad.City))) return true;
            return false;
        }

        private void TryClose()
        {
            if (HasUnsavedData())
            {
                var msg = Res("MsgWizUnsavedClose") ?? "Є незбережені дані. Закрити без збереження?";
                var title = Res("MsgWizUnsavedTitle") ?? "Скасувати";
                if (AppMessageBox.Show(msg, title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
            }
            Close();
        }

        private void Close()
        {
            _cts.Cancel();
            _employeeService.CleanupTempFolder(_tempFolder);
            RequestClose?.Invoke();
        }

        // ===== AI Document Scanning =====
        private async Task AIScanCurrentStepAsync()
        {
            if (!_geminiApiService.IsConfigured)
                return;

            if (IsEuIdCard && (StepIndex == 2 || StepIndex == 4 || StepIndex == 8))
            {
                await AIScanEuIdCardStepAsync(StepIndex);
                return;
            }

            if (_selectedCarouselIndex < 0 || _selectedCarouselIndex >= CarouselItems.Count)
            {
                ToastService.Instance.Warning(Res("MsgUploadFirst"));
                return;
            }

            var selectedDoc = CarouselItems[_selectedCarouselIndex];
            var imagePath = selectedDoc.ImagePath;
            var docKey = selectedDoc.Key;

            if (docKey == "passport" && EmployeeType == "eu_citizen" && _euDocumentType == "id_card")
                docKey = "id_card";
            else if (docKey == "passport2" && EmployeeType == "eu_citizen" && _euDocumentType == "id_card")
                docKey = "id_card_back";

            if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath))
            {
                ToastService.Instance.Warning(Res("MsgUploadFirst"));
                return;
            }

            _cts.Cancel();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            IsAIScanning = true;
            AIScanStatus = Res("AIScanWorking");

            try
            {
                var prompt = AIScanPrompts.GetPrompt(docKey);
                string result;
                if (docKey == "permit" && WorkPermitDoc != null && WorkPermitDoc.IsPdf && !string.IsNullOrEmpty(WorkPermitDoc.PdfPath) && File.Exists(WorkPermitDoc.PdfPath))
                    result = await _geminiApiService.ChatWithFileAsync(WorkPermitDoc.PdfPath, prompt, null, token);
                else
                    result = await _geminiApiService.ChatWithImageAsync(imagePath, prompt, null, token);

                token.ThrowIfCancellationRequested();

                if (result.StartsWith("["))
                {
                    AIScanStatus = FormatAiServiceMessage(result);
                    return;
                }

                var parsed = AIScanPrompts.ValidateAndCleanParsedFields(docKey, AIScanPrompts.ParseResponse(result));
                if (!AIScanPrompts.IsDocumentKindCompatible(docKey, parsed))
                {
                    AIScanStatus = Res("AIScanDocumentTypeMismatch") ?? "AI recognized a different document type. Please check the selected document slot.";
                    return;
                }

                var parsedFieldCount = CountParsedFields(parsed);
                if (parsedFieldCount == 0)
                {
                    AIScanStatus = Res("AIScanNoData");
                    return;
                }

                ApplyParsedDataByKey(docKey, parsed, StepIndex);
                AIScanStatus = string.Format(Res("AIScanDone"), parsedFieldCount);
            }
            catch (OperationCanceledException)
            {
                AIScanStatus = "";
            }
            catch (Exception ex)
            {
                LoggingService.LogError("AIScanDocument", ex);
                AIScanStatus = FormatAiServiceMessage($"[Error: {ex.Message}]");
            }
            finally
            {
                IsAIScanning = false;
            }
        }

        private async Task AIScanEuIdCardStepAsync(int sourceStepIndex)
        {
            if (string.IsNullOrWhiteSpace(PassportPreviewPath) || !File.Exists(PassportPreviewPath))
            {
                ToastService.Instance.Warning(Res("MsgUploadFirst"));
                return;
            }

            _cts.Cancel();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            IsAIScanning = true;
            AIScanStatus = Res("AIScanWorking");

            try
            {
                var totalFields = 0;

                var primaryParsed = await ScanImageDocumentAsync("id_card", PassportPreviewPath, token);
                token.ThrowIfCancellationRequested();
                if (primaryParsed.Count > 0)
                {
                    totalFields += primaryParsed.Count;
                    ApplyParsedDataByKey("id_card", primaryParsed, sourceStepIndex);
                }

                if (!string.IsNullOrWhiteSpace(PassportPage2PreviewPath) && File.Exists(PassportPage2PreviewPath))
                {
                    var secondaryParsed = await ScanImageDocumentAsync("id_card_back", PassportPage2PreviewPath, token);
                    token.ThrowIfCancellationRequested();
                    if (secondaryParsed.Count > 0)
                    {
                        totalFields += secondaryParsed.Count;
                        ApplyParsedDataByKey("id_card_back", secondaryParsed, sourceStepIndex);
                    }
                }

                AIScanStatus = totalFields > 0
                    ? string.Format(Res("AIScanDone"), totalFields)
                    : Res("AIScanNoData");
            }
            catch (OperationCanceledException)
            {
                AIScanStatus = "";
            }
            catch (Exception ex)
            {
                LoggingService.LogError("AIScanEuIdCardStep", ex);
                AIScanStatus = $"Error: {ex.Message}";
            }
            finally
            {
                IsAIScanning = false;
            }
        }

        private async Task<Dictionary<string, string>> ScanImageDocumentAsync(string docKey, string imagePath, CancellationToken token)
        {
            var prompt = AIScanPrompts.GetPrompt(docKey);
            var result = await _geminiApiService.ChatWithImageAsync(imagePath, prompt, null, token);
            if (result.StartsWith("["))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var parsed = AIScanPrompts.ValidateAndCleanParsedFields(docKey, AIScanPrompts.ParseResponse(result));
            return AIScanPrompts.IsDocumentKindCompatible(docKey, parsed)
                ? parsed
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private string GetPrimaryCropLabel() => IsEuIdCard ? Res("CropIdCard1") : Res("CropPassport");
        private string GetSecondaryCropLabel() => IsEuIdCard ? Res("CropIdCard2") : Res("CropPassport2");
        private string GetPrimaryCarouselLabel() => IsEuIdCard ? Res("CarouselIdCard1") : Res("CarouselPassport");
        private string GetSecondaryCarouselLabel() => IsEuIdCard ? Res("CarouselIdCard2") : Res("CarouselPassport2");

        /// <summary>Services/EmployeeScanFiller.cs knows what goes where, the server uses it too.</summary>
        private void ApplyParsedDataByKey(string docKey, Dictionary<string, string> data, int? sourceStepIndex = null)
        {
            new EmployeeScanFiller(Data, IsSingleSideIdCardWithInsuranceScenario).Apply(docKey, data, sourceStepIndex);
            if (docKey == "insurance")
                SyncInsuranceCompanySelection();
            OnPropertyChanged(nameof(RodneCislo));
            OnPropertyChanged(nameof(Data));
            OnPropertyChanged(nameof(IsGenderMale));
            OnPropertyChanged(nameof(IsGenderFemale));
        }

        private void NormalizeInsuranceCompanyFields()
        {
            new EmployeeScanFiller(Data, false).NormalizeInsuranceCompanyFields();
            SyncInsuranceCompanySelection();
        }

        private static int CountParsedFields(IReadOnlyDictionary<string, string> data)
        {
            return data.Keys.Count(key => !key.StartsWith("__", StringComparison.OrdinalIgnoreCase));
        }

        private void SyncInsuranceCompanySelection()
        {
            var match = InsuranceCompanyNormalizer.Normalize(
                Data.InsuranceCompanyShort,
                shortName: Data.InsuranceCompanyShort,
                fullName: Data.InsuranceCompanyFull);

            _selectedInsuranceCompany = match;
            OnPropertyChanged(nameof(SelectedInsuranceCompany));
            OnPropertyChanged(nameof(InsuranceCompanyFullDisplay));
            OnPropertyChanged(nameof(Data));
        }

        private static void ShowDocumentProcessingError(string prefix, Exception ex)
        {
            AppMessageBox.Show($"{prefix}\n\n{ex.Message}", Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
