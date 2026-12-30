using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.Views;
using EmployeeModels = Win11DesktopApp.EmployeeModels;

namespace Win11DesktopApp.ViewModels
{
    public class AddCandidateViewModel : ViewModelBase
    {
        private readonly CandidateService _service;
        private readonly EmployeeService _employeeService;
        private readonly ActivityLogService _activityLogService;
        private readonly string _tempFolder;

        public event Action? RequestClose;
        public event Action? CropSourceChanged;

        public CandidateData Data { get; } = new();

        // ===== Step navigation =====
        private int _stepIndex;
        public int StepIndex
        {
            get => _stepIndex;
            set
            {
                if (SetProperty(ref _stepIndex, value))
                    OnPropertyChanged(nameof(IsLastStep));
            }
        }

        public bool IsLastStep => StepIndex == 2;

        // ===== Step 0: Passport upload =====
        private EmployeeModels.EmployeeDocumentTemp _passportDoc = new();
        public EmployeeModels.EmployeeDocumentTemp PassportDoc
        {
            get => _passportDoc;
            set { SetProperty(ref _passportDoc, value); OnPropertyChanged(nameof(HasPassportImage)); }
        }

        private string _passportPreviewPath = "";
        public string PassportPreviewPath
        {
            get => _passportPreviewPath;
            set
            {
                if (SetProperty(ref _passportPreviewPath, value))
                {
                    OnPropertyChanged(nameof(HasPassportImage));
                    OnPropertyChanged(nameof(CurrentCropImagePath));
                }
            }
        }

        private string _passportFileName = "";
        public string PassportFileName
        {
            get => _passportFileName;
            set => SetProperty(ref _passportFileName, value);
        }

        public bool HasPassportImage => !string.IsNullOrEmpty(PassportPreviewPath);

        // ===== Step 1: Crop photo from passport =====
        private string _croppedPhotoPath = "";
        public string CroppedPhotoPath
        {
            get => _croppedPhotoPath;
            set { SetProperty(ref _croppedPhotoPath, value); OnPropertyChanged(nameof(HasCroppedPhoto)); }
        }

        public bool HasCroppedPhoto => !string.IsNullOrEmpty(_croppedPhotoPath) && File.Exists(_croppedPhotoPath);

        private Int32Rect _cropRect = new Int32Rect(0, 0, 200, 200);
        public Int32Rect CropRect
        {
            get => _cropRect;
            set => SetProperty(ref _cropRect, value);
        }

        public ObservableCollection<string> CropTargets { get; } = new();

        private string _selectedCropTarget = "";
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

        public string CurrentCropImagePath => PassportPreviewPath;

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

        // ===== Step 2: Data fields =====
        private bool _isAllCzech = true;
        public bool IsAllCzech
        {
            get => _isAllCzech;
            set
            {
                if (SetProperty(ref _isAllCzech, value))
                {
                    Data.LocationPreference = value ? "all" : "specific";
                    OnPropertyChanged(nameof(IsSpecificLocation));
                }
            }
        }

        public bool IsSpecificLocation
        {
            get => !_isAllCzech;
            set => IsAllCzech = !value;
        }

        public CandidateWishes Wishes { get; }
        public CandidatePapers Papers { get; }

        // ===== Commands =====
        public ICommand NextCommand { get; }
        public ICommand BackCommand { get; }
        public ICommand CancelCommand { get; }
        public ICommand SaveCommand { get; }
        public ICommand UploadPassportCommand { get; }
        public ICommand ApplyCropCommand { get; }
        public ICommand RotateLeftCommand { get; }
        public ICommand RotateRightCommand { get; }
        public ICommand EnhanceDocumentCommand { get; }

        public AddCandidateViewModel(
            CandidateService? candidateService = null,
            EmployeeService? employeeService = null,
            ActivityLogService? activityLogService = null,
            System.Collections.Generic.IReadOnlyDictionary<string, System.Collections.Generic.IReadOnlyList<string>>? firms = null)
        {
            _service = candidateService ?? throw new InvalidOperationException("CandidateService is not initialized.");
            _employeeService = employeeService ?? throw new InvalidOperationException("EmployeeService is not initialized.");
            _activityLogService = activityLogService ?? throw new InvalidOperationException("ActivityLogService is not initialized.");
            _tempFolder = _employeeService.CreateTempFolder();

            Wishes = new CandidateWishes(Data, firms ?? new System.Collections.Generic.Dictionary<string, System.Collections.Generic.IReadOnlyList<string>>(), _service.GetAllPositions());
            Papers = new CandidatePapers(Data.Files, string.Empty, title => CandidatePapers.PickPicture(_employeeService, _tempFolder, title), path => CandidatePapers.EditPicture(_tempFolder, path));

            CropTargets.Add(Res("CropPassport"));
            CropTargets.Add(Res("CropPhoto"));
            _selectedCropTarget = Res("CropPhoto");

            NextCommand = new RelayCommand(o => GoNext(), o => CanGoNext());
            BackCommand = new RelayCommand(o => GoBack(), o => StepIndex > 0);
            CancelCommand = new RelayCommand(o => Close());
            SaveCommand = new RelayCommand(o => Save(), o => CanSave());

            UploadPassportCommand = new RelayCommand(o => UploadPassport());
            ApplyCropCommand = new RelayCommand(o => ApplyCrop());
            RotateLeftCommand = new RelayCommand(o => RotateCurrentImage(-90));
            RotateRightCommand = new RelayCommand(o => RotateCurrentImage(90));
            EnhanceDocumentCommand = new RelayCommand(o => EnhanceCurrentDocument(), o => !IsCropPhotoMode);
        }

        private void GoNext()
        {
            if (StepIndex == 0 && !HasPassportImage)
            {
                StepIndex = 2;
                return;
            }
            if (StepIndex < 2) StepIndex++;
        }

        private bool CanGoNext()
        {
            if (StepIndex == 0) return true;
            if (StepIndex == 1) return true;
            return false;
        }

        private void GoBack()
        {
            if (StepIndex == 2 && !HasPassportImage)
            {
                StepIndex = 0;
                return;
            }
            if (StepIndex > 0) StepIndex--;
        }

        private bool CanSave()
        {
            return !string.IsNullOrWhiteSpace(Data.FirstName)
                && !string.IsNullOrWhiteSpace(Data.LastName);
        }

        private void Close()
        {
            try { _employeeService.CleanupTempFolder(_tempFolder); } catch (Exception ex) { LoggingService.LogWarning("AddCandidateViewModel.Close", $"Cleanup failed: {ex.Message}"); }
            RequestClose?.Invoke();
        }

        private void Save()
        {
            if (!PolicyService.EnsureWriteAllowed("Зберегти кандидата"))
                return;

            Data.DateAdded = DateTime.Now.ToString("yyyy-MM-dd");

            string? passportPath = null;
            if (_passportDoc != null && !string.IsNullOrEmpty(_passportDoc.ImagePath) && File.Exists(_passportDoc.ImagePath))
                passportPath = _passportDoc.ImagePath;
            else if (_passportDoc != null && !string.IsNullOrEmpty(_passportDoc.PdfPath) && File.Exists(_passportDoc.PdfPath))
                passportPath = _passportDoc.PdfPath;

            string? photoPath = HasCroppedPhoto ? CroppedPhotoPath : null;

            var folder = _service.SaveNewCandidate(Data, photoPath, passportPath, Papers.Changes());
            if (string.IsNullOrEmpty(folder))
            {
                AppMessageBox.Show(Res("CandSaveFail"), Res("TitleError"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _activityLogService.Log("CandidateAdded", "Candidate", "",
                $"{Data.FirstName} {Data.LastName}",
                $"{Data.FirstName} {Data.LastName} ({Data.DesiredPosition})");

            try { _employeeService.CleanupTempFolder(_tempFolder); } catch (Exception ex) { LoggingService.LogWarning("AddCandidateViewModel.Save", $"Cleanup failed: {ex.Message}"); }
            RequestClose?.Invoke();
        }

        // ===== Passport upload =====
        private void UploadPassport()
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Documents|*.jpg;*.jpeg;*.png;*.heic;*.pdf",
                Title = Res("CandSelectPassport")
            };
            if (dialog.ShowDialog() != true) return;

            try
            {
                var temp = _employeeService.PrepareTempDocument(dialog.FileName, _tempFolder, "passport");
                PassportDoc = temp;
                PassportPreviewPath = temp.IsPdf ? string.Empty : temp.ImagePath;
                PassportFileName = Path.GetFileName(dialog.FileName);
                OnPropertyChanged(nameof(PassportDoc));
                CropSourceChanged?.Invoke();
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(ex.Message, Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ===== Crop =====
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
                if (string.IsNullOrEmpty(PassportPreviewPath))
                {
                    AppMessageBox.Show(Res("MsgDocNotLoaded"), Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                var dest = Path.Combine(_tempFolder, $"candidate_photo_{Guid.NewGuid():N}.jpg");
                try
                {
                    _employeeService.CreateCroppedPhoto(PassportPreviewPath, CropRect, dest);
                    ReplaceCroppedPhoto(dest);
                }
                catch (Exception ex)
                {
                    AppMessageBox.Show(ex.Message, Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            else
            {
                AppMessageBox.Show(Res("MsgCropHint"), Res("MsgHint"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void RotateCurrentImage(int angle)
        {
            if (string.IsNullOrEmpty(PassportPreviewPath))
            {
                AppMessageBox.Show(Res("MsgNoImageRotate"), Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                var rotatedPath = Path.Combine(_tempFolder, $"rot_{Guid.NewGuid():N}.jpg");
                _employeeService.RotateImage(PassportPreviewPath, angle, rotatedPath);
                PassportPreviewPath = rotatedPath;
                if (PassportDoc != null) PassportDoc.ImagePath = rotatedPath;
                OnPropertyChanged(nameof(CurrentCropImagePath));
                CropSourceChanged?.Invoke();
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(ex.Message, Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void EnhanceCurrentDocument()
        {
            if (string.IsNullOrEmpty(PassportPreviewPath) || !File.Exists(PassportPreviewPath))
            {
                AppMessageBox.Show(Res("MsgUploadFirst"), Res("MsgHint"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ImageEditorWindow editor;
            try
            {
                editor = new ImageEditorWindow(PassportPreviewPath);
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
                var newPath = Path.Combine(_tempFolder, $"enh_{Guid.NewGuid():N}{Path.GetExtension(PassportPreviewPath)}");
                try
                {
                    SafeFileService.CopyFile(editor.ResultPath, newPath);
                    SafeFileService.DeleteFile(editor.ResultPath);
                }
                catch (Exception ex) { LoggingService.LogWarning("AddCandidateViewModel.EnhanceCurrentDocument", $"Copy enhanced image failed: {ex.Message}"); newPath = editor.ResultPath; }

                PassportPreviewPath = newPath;
                if (PassportDoc != null) PassportDoc.ImagePath = newPath;
                OnPropertyChanged(nameof(CurrentCropImagePath));
                CropSourceChanged?.Invoke();
            }
        }
    }
}
