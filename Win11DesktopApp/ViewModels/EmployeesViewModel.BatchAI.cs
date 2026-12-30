using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using ClosedXML.Excel;
using Win11DesktopApp.Models;
using EmployeeModels = Win11DesktopApp.EmployeeModels;
using Win11DesktopApp.Converters;
using Win11DesktopApp.Services;
using Win11DesktopApp.Views;

namespace Win11DesktopApp.ViewModels
{
    public class BatchAIValidationResultItem : ViewModelBase
    {
        public string EmployeeName { get; set; } = string.Empty;
        public string EmployeeFolder { get; set; } = string.Empty;
        public string DocumentName { get; set; } = string.Empty;
        public string DocumentPath { get; set; } = string.Empty;
        public bool CanOpenDocument => !string.IsNullOrWhiteSpace(DocumentPath) && File.Exists(DocumentPath);
        public string FieldKey { get; set; } = string.Empty;
        public string FieldDisplayName { get; set; } = string.Empty;
        private string _currentValue = string.Empty;
        public string CurrentValue
        {
            get => _currentValue;
            set => SetProperty(ref _currentValue, value);
        }

        public string SuggestedValue { get; set; } = string.Empty;
        private string _severity = "ok";
        public string Severity
        {
            get => _severity;
            set => SetProperty(ref _severity, value);
        }

        private string _message = string.Empty;
        public string Message
        {
            get => _message;
            set => SetProperty(ref _message, value);
        }

        private bool _canApply;
        public bool CanApply
        {
            get => _canApply;
            set => SetProperty(ref _canApply, value);
        }

        private bool _isApplied;
        public bool IsApplied
        {
            get => _isApplied;
            set => SetProperty(ref _isApplied, value);
        }
    }

    public partial class EmployeesViewModel
    {
        private void OpenBatchAIValidation()
        {
            if (!_geminiApiService.IsConfigured)
            {
                BatchAIStatusMessage = Res("AIChatNoModel");
                IsBatchAIValidationOpen = true;
                return;
            }

            BatchAICheckOnlySelected = IsSelectionMode && Employees.Any(e => e.IsSelected);
            BatchAIProgressCurrent = 0;
            BatchAIProgressTotal = 0;
            ClearBatchAIAction();
            BatchAIResults.Clear();
            OnPropertyChanged(nameof(HasBatchAIResults));
            ShowBatchAIOptions = true;
            BatchAIStatusMessage = GetString("EmpAIIntroMessage") ?? "Виберіть, які документи перевірити. Якщо увімкнений режим вибору, можна перевірити тільки позначених працівників.";
            IsBatchAIValidationOpen = true;
        }

        private async Task RunBatchAIValidationAsync()
        {
            if (!_geminiApiService.IsConfigured)
            {
                BatchAIStatusMessage = Res("AIChatNoModel");
                return;
            }

            if (!BatchAICheckPassport && !BatchAICheckVisa && !BatchAICheckInsurance && !BatchAICheckPermit)
            {
                BatchAIStatusMessage = GetString("EmpAISelectDocType") ?? "Виберіть хоча б один тип документа.";
                return;
            }

            var employeesToCheck = BatchAICheckOnlySelected
                ? Employees.Where(e => e.IsSelected).ToList()
                : Employees.ToList();

            if (employeesToCheck.Count == 0)
            {
                BatchAIStatusMessage = GetString("EmpAINoEmployeesToCheck") ?? "Немає працівників для перевірки.";
                return;
            }

            _batchAICts?.Cancel();
            _batchAICts = new CancellationTokenSource();
            IsBatchAIValidationRunning = true;
            ShowBatchAIOptions = false;
            BatchAIProgressCurrent = 0;
            BatchAIProgressTotal = employeesToCheck.Count;
            ClearBatchAIAction();
            BatchAIResults.Clear();
            OnPropertyChanged(nameof(HasBatchAIResults));

            var checkedDocuments = 0;
            var skippedDocuments = 0;

            try
            {
                foreach (var employee in employeesToCheck)
                {
                    _batchAICts.Token.ThrowIfCancellationRequested();
                    BatchAIProgressCurrent++;
                    BatchAIStatusMessage = string.Format(GetString("EmpAICheckingProgressFmt") ?? "Перевірка {0}/{1}: {2}", BatchAIProgressCurrent, BatchAIProgressTotal, employee.FullName);
                    SetBatchAIAction(employee.FullName, GetString("EmpAIStageProfile") ?? "Профіль", GetString("EmpAIStageLoadingEmployeeData") ?? "Завантажую дані працівника");
                    await Dispatcher.Yield(DispatcherPriority.Background);

                    var data = _employeeService.LoadEmployeeData(employee.EmployeeFolder);
                    if (data == null)
                    {
                        AddBatchAIResult(employee.FullName, employee.EmployeeFolder, GetString("EmpAIStageProfile") ?? "Профіль", string.Empty, "error", GetString("EmpAIProfileReadError") ?? "Не вдалося прочитати employee.json.");
                        continue;
                    }

                    if (BatchAICheckPassport)
                        await ValidateBatchDocumentAsync(employee, data, "passport", _batchAICts.Token, counters => { checkedDocuments += counters.Checked; skippedDocuments += counters.Skipped; });

                    if (BatchAICheckVisa)
                        await ValidateBatchDocumentAsync(employee, data, "visa", _batchAICts.Token, counters => { checkedDocuments += counters.Checked; skippedDocuments += counters.Skipped; });

                    if (BatchAICheckInsurance)
                        await ValidateBatchDocumentAsync(employee, data, "insurance", _batchAICts.Token, counters => { checkedDocuments += counters.Checked; skippedDocuments += counters.Skipped; });

                    if (BatchAICheckPermit)
                        await ValidateBatchDocumentAsync(employee, data, "permit", _batchAICts.Token, counters => { checkedDocuments += counters.Checked; skippedDocuments += counters.Skipped; });
                }

                if (BatchAIResults.Count == 0)
                    AddBatchAIResult(
                        GetString("EmpAIAllEmployeesLabel") ?? "Усі працівники",
                        string.Empty,
                        GetString("EmpAICheckLabel") ?? "AI перевірка",
                        string.Empty,
                        "ok",
                        GetString("EmpAINoDiscrepancies") ?? "Критичних розбіжностей не знайдено.");

                ClearBatchAIAction();
                BatchAIStatusMessage = string.Format(
                    GetString("EmpAIDoneSummaryFmt") ?? "Готово. Працівників: {0}, документів перевірено: {1}, пропущено без файла: {2}, результатів: {3}.",
                    employeesToCheck.Count, checkedDocuments, skippedDocuments, BatchAIResults.Count);
            }
            catch (OperationCanceledException)
            {
                ClearBatchAIAction();
                BatchAIStatusMessage = string.Format(
                    GetString("EmpAICancelledSummaryFmt") ?? "Скасовано. Перевірено працівників: {0}/{1}.",
                    Math.Max(0, BatchAIProgressCurrent - 1), BatchAIProgressTotal);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeesViewModel.RunBatchAIValidation", ex);
                BatchAIStatusMessage = string.Format(Res("MsgErrorFmt"), ex.Message);
            }
            finally
            {
                IsBatchAIValidationRunning = false;
                _batchAICts?.Dispose();
                _batchAICts = null;
            }
        }

        private async Task ValidateBatchDocumentAsync(
            EmployeeModels.EmployeeSummary employee,
            EmployeeModels.EmployeeData data,
            string documentType,
            CancellationToken token,
            Action<(int Checked, int Skipped)> updateCounters)
        {
            var (docName, docKey, filePath) = GetBatchDocumentInfo(employee.EmployeeFolder, data, documentType);
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                SetBatchAIAction(employee.FullName, docName, GetString("EmpAISkippedFileNotFound") ?? "Пропущено: файл не знайдено");
                updateCounters((0, 1));
                return;
            }

            SetBatchAIAction(employee.FullName, docName, GetString("EmpAIReadingDocument") ?? "AI читає документ");
            await Dispatcher.Yield(DispatcherPriority.Background);
            using var documentCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            documentCts.CancelAfter(TimeSpan.FromSeconds(90));
            using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(documentCts.Token);
            var stageTask = RunBatchReadingStagesAsync(employee.FullName, docName, documentType, stageCts.Token);
            Dictionary<string, string> extracted;
            try
            {
                extracted = await ScanBatchDocumentAsync(filePath, docKey, documentCts.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                SetBatchAIAction(employee.FullName, docName, GetString("EmpAITimeoutStage") ?? "AI не відповів за відведений час");
                AddBatchAIResult(employee.FullName, employee.EmployeeFolder, docName, filePath, "warning", GetString("EmpAITimeoutMessage") ?? "Пропущено: AI не відповів за 90 секунд. Перевірка продовжилась далі.");
                updateCounters((0, 1));
                return;
            }
            finally
            {
                stageCts.Cancel();
                try { await stageTask; } catch (OperationCanceledException) { }
            }
            updateCounters((1, 0));

            if (extracted.Count == 0)
            {
                SetBatchAIAction(employee.FullName, docName, GetString("EmpAICannotReadStage") ?? "AI не зміг прочитати документ");
                AddBatchAIResult(employee.FullName, employee.EmployeeFolder, docName, filePath, "warning", GetString("EmpAICannotReadMessage") ?? "AI не зміг прочитати документ або відповідь була порожня.");
                return;
            }

            SetBatchAIAction(employee.FullName, docName, string.Format(GetString("EmpAIFoundFieldsFmt") ?? "Знайдено: {0}", FormatFoundBatchFields(extracted)));
            await Dispatcher.Yield(DispatcherPriority.Background);

            if (!AIScanPrompts.IsDocumentKindCompatible(docKey, extracted))
            {
                var kind = AIScanPrompts.GetDocumentKind(extracted);
                AddBatchAIResult(employee.FullName, employee.EmployeeFolder, docName, filePath, "warning", string.Format(GetString("EmpAIWrongDocKindFmt") ?? "AI розпізнав інший тип документа: {0}.", kind));
            }

            SetBatchAIAction(employee.FullName, docName, GetString("EmpAIStageCompareIdentity") ?? "Звіряю ім'я, прізвище і дату народження");
            foreach (var fieldKey in EmployeeAiCheck.FieldsOf(documentType, data))
                if (fieldKey != "Gender" || EmployeeAiCheck.GenderOf(extracted).Length > 0)
                    SetBatchAIAction(employee.FullName, docName, string.Format(GetString("EmpAIStageCompareFieldFmt") ?? "Звіряю: {0}", GetBatchFieldName(fieldKey)));

            foreach (var item in EmployeeAiCheck.Compare(documentType, data, extracted))
                AddBatchFinding(employee, docName, filePath, item);
        }

        private string GetBatchFieldName(string fieldKey)
        {
            return fieldKey switch
            {
                "FirstName" => GetString("EmpAIFieldFirstName") ?? "Ім'я",
                "LastName" => GetString("EmpAIFieldLastName") ?? "Прізвище",
                "BirthDate" => GetString("EmpAIFieldBirthDate") ?? "Дата народження",
                "PassportNumber" => GetString("EmpAIFieldPassportNumber") ?? "Номер паспорта/ID",
                "RodneCislo" => GetString("DetFieldRodneCislo") ?? "Ідентифікаційний код",
                "PassportExpiry" => GetString("PdfFieldValidTo") ?? "Дійсний до",
                "PassportAuthority" => GetString("EmpAIFieldPassportAuthority") ?? "Ким виданий паспорт",
                "PassportCity" => GetString("DetFieldBirthCity") ?? "Місто народження",
                "PassportCountry" => GetString("DetFieldBirthCountry") ?? "Країна народження",
                "Citizenship" => GetString("DetFieldCitizenship") ?? "Громадянство",
                "IssuingCountry" => GetString("DetFieldIssuingCountry") ?? "Країна видачі",
                "WorkPermitName" => GetString("HistFieldWorkPermitName") ?? "Назва документа",
                "Gender" => GetString("WizGender") ?? "Стать",
                "VisaNumber" => GetString("EmpAIFieldVisaNumber") ?? "Номер візи/карти",
                "VisaStartDate" => GetString("HistFieldVisaStartDate") ?? "Початок візи",
                "VisaExpiry" => GetString("EmpAIFieldVisaEnd") ?? "Кінець візи",
                "VisaAuthority" => GetString("EmpAIFieldVisaAuthority") ?? "Орган візи",
                "InsuranceCompanyShort" => GetString("EmpAIFieldInsuranceShort") ?? "Страхова",
                "InsuranceNumber" => GetString("DetFieldInsNum") ?? "Номер страховки",
                "InsuranceExpiry" => GetString("EmpAIFieldInsuranceEnd") ?? "Кінець страховки",
                "WorkPermitNumber" => GetString("DetFieldWpNumber") ?? "Номер дозволу",
                "WorkPermitIssueDate" => GetString("EmpAIFieldPermitStart") ?? "Початок дозволу",
                "WorkPermitExpiry" => GetString("EmpAIFieldPermitEnd") ?? "Кінець дозволу",
                "WorkPermitAuthority" => GetString("EmpAIFieldPermitAuthority") ?? "Орган дозволу",
                _ => fieldKey
            };
        }

        private void AddBatchFinding(EmployeeModels.EmployeeSummary employee, string docName, string documentPath, AiCheckItem item)
        {
            var (name, current, suggested) = (GetBatchFieldName(item.Field), item.Current, item.Suggested);
            if (item.Kind == AiCheckKind.Same)
                return;
            if (item.Kind == AiCheckKind.Unsure)
            {
                AddBatchAIResult(employee.FullName, employee.EmployeeFolder, docName, documentPath, "warning", string.Format(GetString("EmpAILowConfidenceFmt") ?? "{0}: AI не впевнений у значенні '{1}', пропущено.", name, suggested));
                return;
            }

            var message = (item.Kind, item.Field) switch
            {
                (AiCheckKind.Empty, _) => string.Format(GetString("EmpAIFieldEmptyFoundFmt") ?? "{0}: поле порожнє у профілі, у документі знайдено '{1}'.", name, suggested),
                (AiCheckKind.Letters, _) => string.Format(GetString("EmpAIFieldDiacriticUpgradeFmt") ?? "{0}: у профілі без гачків '{1}', у документі '{2}'.", name, current, suggested),
                (AiCheckKind.Similar, "FirstName") => string.Format(GetString("EmpAIFirstNameOcrFmt") ?? "Ім'я схоже на OCR-помилку, перевірте вручну: профіль '{0}', документ '{1}'.", current, suggested),
                (AiCheckKind.Similar, _) => string.Format(GetString("EmpAILastNameOcrFmt") ?? "Прізвище схоже на OCR-помилку, перевірте вручну: профіль '{0}', документ '{1}'.", current, suggested),
                (_, "FirstName") => string.Format(GetString("EmpAIFirstNameMismatchFmt") ?? "Ім'я не збігається: профіль '{0}', документ '{1}'.", current, suggested),
                (_, "LastName") => string.Format(GetString("EmpAILastNameMismatchFmt") ?? "Прізвище не збігається: профіль '{0}', документ '{1}'.", current, suggested),
                (_, "BirthDate") => string.Format(GetString("EmpAIBirthDateMismatchFmt") ?? "Дата народження не збігається: профіль '{0}', документ '{1}'.", current, suggested),
                _ => string.Format(GetString("EmpAIFieldMismatchFmt") ?? "{0}: профіль '{1}', документ '{2}'.", name, current, suggested)
            };
            AddBatchAIResult(
                employee.FullName,
                employee.EmployeeFolder,
                docName,
                documentPath,
                item.Kind is AiCheckKind.Empty or AiCheckKind.Letters ? "missing" : "warning",
                message,
                item.Field,
                name,
                current,
                suggested,
                canApply: item.Kind != AiCheckKind.Similar);
        }

        private void SetBatchAIAction(string employeeName, string documentName, string fieldName)
        {
            BatchAICurrentEmployee = employeeName;
            BatchAICurrentDocument = documentName;
            BatchAICurrentField = fieldName;
        }

        private void ClearBatchAIAction()
        {
            BatchAICurrentEmployee = string.Empty;
            BatchAICurrentDocument = string.Empty;
            BatchAICurrentField = string.Empty;
        }

        private async Task RunBatchReadingStagesAsync(
            string employeeName,
            string docName,
            string documentType,
            CancellationToken token)
        {
            var stages = GetBatchReadingStages(documentType);
            var index = 0;

            while (!token.IsCancellationRequested)
            {
                SetBatchAIAction(employeeName, docName, stages[index % stages.Length]);
                index++;
                await Task.Delay(1200, token);
            }
        }

        private string[] GetBatchReadingStages(string documentType)
        {
            return documentType switch
            {
                "passport" => new[]
                {
                    GetString("EmpAIStagePassportName") ?? "AI шукає ім'я та прізвище",
                    GetString("EmpAIStagePassportBirthDate") ?? "AI шукає дату народження",
                    GetString("EmpAIStagePassportNumber") ?? "AI шукає номер паспорта / ID",
                    GetString("EmpAIStagePassportExpiry") ?? "AI шукає термін дії",
                    GetString("EmpAIStagePassportCountry") ?? "AI перевіряє країну і громадянство"
                },
                "visa" => new[]
                {
                    GetString("EmpAIStageVisaNumber") ?? "AI шукає номер візи / карти",
                    GetString("EmpAIStageVisaStart") ?? "AI шукає початок візи",
                    GetString("EmpAIStageVisaEnd") ?? "AI шукає кінець візи",
                    GetString("EmpAIStageVisaAuthority") ?? "AI шукає орган видачі",
                    GetString("EmpAIStageVisaName") ?? "AI перевіряє ім'я на документі"
                },
                "insurance" => new[]
                {
                    GetString("EmpAIStageInsuranceCompany") ?? "AI шукає страхову компанію",
                    GetString("EmpAIStageInsuranceNumber") ?? "AI шукає номер страховки",
                    GetString("EmpAIStageInsuranceExpiry") ?? "AI шукає термін дії страховки",
                    GetString("EmpAIStageInsuranceOwner") ?? "AI перевіряє власника страховки"
                },
                "permit" => new[]
                {
                    GetString("EmpAIStagePermitNumber") ?? "AI шукає номер дозволу",
                    GetString("EmpAIStagePermitIssueDate") ?? "AI шукає дату видачі дозволу",
                    GetString("EmpAIStagePermitExpiry") ?? "AI шукає кінець дозволу",
                    GetString("EmpAIStageVisaAuthority") ?? "AI шукає орган видачі",
                    GetString("EmpAIStagePermitName") ?? "AI перевіряє ім'я на дозволі"
                },
                _ => new[] { GetString("EmpAIReadingDocument") ?? "AI читає документ" }
            };
        }

        private string FormatFoundBatchFields(Dictionary<string, string> extracted)
        {
            var visible = extracted
                .Where(kv => !kv.Key.StartsWith("__", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                .Take(4)
                .Select(kv => $"{kv.Key}={kv.Value}");

            var text = string.Join("; ", visible);
            return string.IsNullOrWhiteSpace(text) ? (GetString("EmpAINoDataFoundLabel") ?? "дані не знайдено") : text;
        }

        private async Task<Dictionary<string, string>> ScanBatchDocumentAsync(string filePath, string docKey, CancellationToken token)
        {
            var prompt = AIScanPrompts.GetPrompt(docKey);
            var result = string.Equals(Path.GetExtension(filePath), ".pdf", StringComparison.OrdinalIgnoreCase)
                ? await _geminiApiService.ChatWithFileAsync(filePath, prompt, ct: token)
                : await _geminiApiService.ChatWithImageAsync(filePath, prompt, ct: token);

            if (GeminiApiService.IsFailureResponse(result))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            return AIScanPrompts.ValidateAndCleanParsedFields(docKey, AIScanPrompts.ParseResponse(result));
        }

        private (string Name, string DocKey, string FilePath) GetBatchDocumentInfo(
            string employeeFolder,
            EmployeeModels.EmployeeData data,
            string documentType)
        {
            var name = documentType switch
            {
                "passport" => GetString("EmpAiCheckPassport") ?? "Паспорт / ID-карта",
                "visa" => GetString("EmpAiCheckVisa") ?? "Віза / карта побиту",
                "insurance" => GetString("DetDocInsurance") ?? "Страховка",
                "permit" => GetString("ChkWorkPermit") ?? "Дозвіл на роботу",
                _ => documentType
            };
            return (name, EmployeeAiCheck.PromptKeyOf(documentType, data), ResolveBatchDocumentPath(employeeFolder, EmployeeAiCheck.FileOf(documentType, data)));
        }

        private static string ResolveBatchDocumentPath(string employeeFolder, string? storedPath)
        {
            if (string.IsNullOrWhiteSpace(storedPath))
                return string.Empty;

            if (Path.IsPathRooted(storedPath) && File.Exists(storedPath))
                return storedPath;

            var combined = Path.Combine(employeeFolder, storedPath);
            return File.Exists(combined) ? combined : storedPath;
        }

        private async Task ApplyBatchAISuggestionAsync(BatchAIValidationResultItem item)
        {
            if (item == null || !item.CanApply || item.IsApplied || string.IsNullOrWhiteSpace(item.EmployeeFolder))
                return;

            try
            {
                var data = _employeeService.LoadEmployeeData(item.EmployeeFolder);
                if (data == null)
                {
                    item.Message = $"{item.Message} {GetString("EmpAIApplyReadProfileErrorSuffix") ?? "Не вдалося прочитати профіль для заповнення."}";
                    return;
                }

                var valueToApply = EmployeeAiCheck.ToSave(item.FieldKey, item.SuggestedValue);
                if (!SetBatchEmployeeField(data, item.FieldKey, valueToApply))
                {
                    item.Message = $"{item.Message} {GetString("EmpAIApplyUnsupportedFieldSuffix") ?? "Це поле поки не підтримує автоматичне заповнення."}";
                    return;
                }

                if (!_employeeService.SaveEmployeeData(item.EmployeeFolder, data))
                {
                    item.Message = $"{item.Message} {GetString("EmpAIApplySaveFailedSuffix") ?? "Не вдалося зберегти зміну."}";
                    return;
                }

                await _employeeService.AddHistoryEntry(item.EmployeeFolder, data.UniqueId, new EmployeeModels.EmployeeHistoryEntry
                {
                    EventType = "ProfileChanged",
                    Action = GetString("EmpAIHistoryActionBulkFill") ?? "AI масове заповнення",
                    Field = item.FieldDisplayName,
                    OldValue = item.CurrentValue,
                    NewValue = valueToApply,
                    Description = string.Format(GetString("EmpAIHistoryDescBulkFillFmt") ?? "AI масово заповнив {0}: {1} → {2}", item.FieldDisplayName, item.CurrentValue, valueToApply)
                });

                item.IsApplied = true;
                item.CanApply = false;
                item.CurrentValue = valueToApply;
                item.Severity = "ok";
                item.Message = string.Format(GetString("EmpAIAppliedMessageFmt") ?? "{0}: заповнено значенням '{1}'.", item.FieldDisplayName, valueToApply);
                SetBatchAIAction(item.EmployeeName, item.DocumentName, string.Format(GetString("EmpAIAppliedStageFmt") ?? "Заповнено: {0}", item.FieldDisplayName));

                await LoadEmployeesAsync();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("EmployeesViewModel.ApplyBatchAISuggestion", ex);
                item.Message = $"{item.Message} {string.Format(GetString("MsgErrorFmt") ?? "Помилка: {0}", ex.Message)}";
            }
        }

        private void OpenBatchAIDocument(BatchAIValidationResultItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.DocumentPath) || !File.Exists(item.DocumentPath))
                return;

            try
            {
                ServerExplorer.OpenFile(item.DocumentPath);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("EmployeesViewModel.OpenBatchAIDocument", ex.Message);
                item.Message = $"{item.Message} {string.Format(GetString("MsgOpenDocumentFailedFmt") ?? "Не вдалося відкрити документ: {0}", ex.Message)}";
            }
        }

        private static bool SetBatchEmployeeField(EmployeeModels.EmployeeData data, string fieldKey, string value)
        {
            switch (fieldKey)
            {
                case "FirstName": data.FirstName = value; return true;
                case "LastName": data.LastName = value; return true;
                case "BirthDate": data.BirthDate = value; return true;
                case "RodneCislo": data.RodneCislo = value; data.HasRodneCisloData = true; return true;
                case "PassportNumber": data.PassportNumber = value; return true;
                case "PassportExpiry": data.PassportExpiry = value; return true;
                case "PassportAuthority": data.PassportAuthority = value; return true;
                case "PassportCity": data.PassportCity = value; return true;
                case "PassportCountry": data.PassportCountry = value; return true;
                case "Citizenship": data.Citizenship = value; return true;
                case "IssuingCountry": data.IssuingCountry = value; return true;
                case "VisaNumber": data.VisaNumber = value; return true;
                case "VisaStartDate": data.VisaStartDate = value; return true;
                case "VisaExpiry": data.VisaExpiry = value; return true;
                case "VisaAuthority": data.VisaAuthority = value; return true;
                case "InsuranceCompanyShort": data.InsuranceCompanyShort = value; return true;
                case "InsuranceNumber": data.InsuranceNumber = value; return true;
                case "InsuranceExpiry": data.InsuranceExpiry = value; return true;
                case "WorkPermitNumber": data.WorkPermitNumber = value; return true;
                case "WorkPermitIssueDate": data.WorkPermitIssueDate = value; return true;
                case "WorkPermitExpiry": data.WorkPermitExpiry = value; return true;
                case "WorkPermitAuthority": data.WorkPermitAuthority = value; return true;
                case "WorkPermitName": data.WorkPermitName = value; return true;
                case "Gender": data.Gender = value; return true;
                default: return false;
            }
        }

        private void AddBatchAIResult(
            string employeeName,
            string employeeFolder,
            string docName,
            string documentPath,
            string severity,
            string message,
            string fieldKey = "",
            string fieldDisplayName = "",
            string currentValue = "",
            string suggestedValue = "",
            bool canApply = false)
        {
            BatchAIResults.Add(new BatchAIValidationResultItem
            {
                EmployeeName = employeeName,
                EmployeeFolder = employeeFolder,
                DocumentName = docName,
                DocumentPath = documentPath,
                FieldKey = fieldKey,
                FieldDisplayName = fieldDisplayName,
                CurrentValue = currentValue,
                SuggestedValue = suggestedValue,
                Severity = severity,
                Message = message,
                CanApply = canApply
            });
            OnPropertyChanged(nameof(HasBatchAIResults));
        }
    }
}

