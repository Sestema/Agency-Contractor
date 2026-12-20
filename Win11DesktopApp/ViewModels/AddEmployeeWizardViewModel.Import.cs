using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Win11DesktopApp.Helpers;
using Win11DesktopApp.Services;
using Win11DesktopApp.Views;
using EmployeeModels = Win11DesktopApp.EmployeeModels;

namespace Win11DesktopApp.ViewModels
{
    // "Take from another folder": fills the wizard with a person from another workspace of this PC.
    public partial class AddEmployeeWizardViewModel
    {
        private const int WorkStep = 5;

        private readonly OtherWorkspaceEmployeeService? _otherWorkspaceEmployeeService;

        public ICommand ImportFromOtherWorkspaceCommand { get; }

        public bool CanImportFromOtherWorkspace { get; }

        private async Task ImportFromOtherWorkspaceAsync()
        {
            if (_otherWorkspaceEmployeeService == null || IsAIScanning)
                return;

            var picker = new ImportEmployeeWindow(_otherWorkspaceEmployeeService.GetOtherWorkspaces());
            var owner = Application.Current?.MainWindow;
            if (owner != null && owner.IsLoaded)
                picker.Owner = owner;
            if (picker.ShowDialog() != true || picker.SelectedPerson is not { } person)
                return;

            if (HasUnsavedData()
                && AppMessageBox.Show(Res("WizImportReplaceConfirm"), Res("WizImportTitle"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            IsAIScanning = true;
            AIScanStatus = Res("WizImportCopying");
            var importFolder = Path.Combine(_tempFolder, "import_" + Guid.NewGuid().ToString("N"));
            try
            {
                // In the background: OneDrive may have to download the files first.
                var files = await Task.Run(() => OtherWorkspaceEmployeeService.CopyDocuments(person, importFolder));
                if (_cts.IsCancellationRequested)
                {
                    _employeeService.CleanupTempFolder(_tempFolder);
                    return;
                }

                ApplyImportedPerson(person.Data, files);
            }
            catch (Exception ex)
            {
                ErrorHandler.Report("AddEmployeeWizard.Import", ex, ErrorSeverity.Error);
            }
            finally
            {
                IsAIScanning = false;
                AIScanStatus = string.Empty;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        internal void ApplyImportedPerson(EmployeeModels.EmployeeData source, ImportedEmployeeFiles files)
        {
            ClearDocuments();
            OtherWorkspaceEmployeeService.CopyPersonalData(source, Data);

            // The ID card choice switches the visa off by itself, so it goes before the visa.
            EuDocumentType = source.EuDocumentType == "id_card" ? "id_card" : "passport";
            VisaDocType = source.VisaDocType == "id_card" ? "id_card" : "visa_sticker";
            HasVisa = source.EmployeeType is "visa" or "work_permit" || files.Files.ContainsKey("visa");
            HasVisaPage2 = files.Files.ContainsKey("visa_page2");
            HasInsurance = source.EmployeeType != "passport_only" || files.Files.ContainsKey("insurance");
            HasWorkPermit = source.EmployeeType == "work_permit" || files.Files.ContainsKey("work_permit");
            HasPassportPage2 = files.Files.ContainsKey("passport_page2");

            foreach (var (type, path) in files.Files.Where(item => item.Key != OtherWorkspaceEmployeeService.PhotoKey))
                ProcessUploadedFile(path, type);

            if (files.Files.TryGetValue(OtherWorkspaceEmployeeService.PhotoKey, out var photo))
            {
                var prepared = _employeeService.PrepareTempDocument(photo, _tempFolder, $"employee_photo_{Guid.NewGuid():N}");
                if (!prepared.IsPdf && File.Exists(prepared.ImagePath))
                    ReplaceCroppedPhoto(prepared.ImagePath);
            }

            SyncInsuranceCompanySelection();
            OnPropertyChanged(string.Empty); // every field of the wizard may have changed

            if (files.Missing.Count > 0)
            {
                AppMessageBox.Show(
                    string.Format(Res("WizImportMissingFmt"), string.Join(", ", files.Missing.Select(DocumentLabel))),
                    Res("WizImportTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            // Everything is here: go straight to the new position and dates. Otherwise the documents need attention first.
            if (files.Missing.Count == 0 && !string.IsNullOrEmpty(PassportPreviewPath))
                StepIndex = WorkStep;
            else
                ToastService.Instance.Info(string.Format(Res("WizImportAddDocumentsFmt"), $"{Data.FirstName} {Data.LastName}"));
        }

        /// <summary>Removes the documents of a person who was picked or uploaded before.</summary>
        private void ClearDocuments()
        {
            PassportDoc = new EmployeeModels.EmployeeDocumentTemp();
            PassportPage2Doc = new EmployeeModels.EmployeeDocumentTemp();
            VisaDoc = new EmployeeModels.EmployeeDocumentTemp();
            VisaPage2Doc = new EmployeeModels.EmployeeDocumentTemp();
            InsuranceDoc = new EmployeeModels.EmployeeDocumentTemp();
            WorkPermitDoc = new EmployeeModels.EmployeeDocumentTemp();
            PassportPreviewPath = string.Empty;
            PassportPage2PreviewPath = string.Empty;
            VisaPreviewPath = string.Empty;
            VisaPage2PreviewPath = string.Empty;
            InsurancePreviewPath = string.Empty;
            WorkPermitPreviewPath = string.Empty;
            WorkPermitFileName = string.Empty;
            WorkPermitPagePreviews.Clear();
            ReplaceCroppedPhoto(string.Empty);
            RefreshCarousel();
        }

        private static string DocumentLabel(string type) => type switch
        {
            "passport" or "passport_page2" => Res("CropPassport"),
            "visa" or "visa_page2" => Res("CropVisa"),
            "insurance" => Res("CropInsurance"),
            "work_permit" => Res("CropPermit"),
            _ => Res("CropPhoto")
        };
    }
}
