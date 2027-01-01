using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>
    /// Only with the server: when somebody else changes the finances, the new data is read quietly and only the rows that differ
    /// are changed. The table stays where it is. With a folder everything works as before.
    /// </summary>
    public partial class SalaryViewModel
    {
        private enum RefreshResult { Done, Again, Failed }

        private static readonly TimeSpan RowRefreshDelay = TimeSpan.FromSeconds(1.2);
        private static readonly TimeSpan RowRefreshRetryDelay = TimeSpan.FromSeconds(10);
        private const int RowRefreshTries = 4;

        // All of these are used only by the UI thread.
        private bool _refreshRunning;
        private bool _refreshWanted;
        private bool _refreshRowsWanted;
        private bool _refreshStopped;
        private bool _expensesWaiting;
        private bool _deferredFullLoad;
        private int _expenseVersion;
        private readonly SemaphoreSlim _expenseSaveGate = new(1, 1);

        /// <summary>Rows that somebody else has just changed; the table points at them for a moment.</summary>
        public event Action<IReadOnlyCollection<SalaryEntry>>? RowsRefreshed;
        /// <summary>Ids of the expenses that somebody else has just changed.</summary>
        public event Action<IReadOnlyCollection<string>>? ExpensesRefreshed;

        /// <summary>Only the server has several people paying at the same time. A test may switch it on with a folder.</summary>
        internal bool ReadsAdvancesBeforePaying { get; set; } = ServerWorkspace.IsActive;
        private string? _paidRefusal;

        /// <summary>
        /// Right before paying: an advance added elsewhere a moment ago must be taken off. When there is one, the new sum is shown
        /// and nothing is paid; the next press pays it.
        /// </summary>
        private async Task<(bool AsShown, Action? LastCheck)> AreAdvancesAsShownAsync(IReadOnlyList<SalaryEntry> entries, int year, int month)
        {
            _paidRefusal = null;
            if (!ReadsAdvancesBeforePaying)
                return (true, null);

            // Read before the sums on the screen: an advance that comes in between is then noticed, not missed.
            var monthKey = $"{year:D4}-{month:D2}";
            var requests = entries.Select(entry => (requestKey: KeyOfEntry(entry), employeeId: entry.EmployeeId, employeeFolder: entry.EmployeeFolder, firmName: entry.FirmName)).Distinct().ToList();
            var seen = await Task.Run(() => _financeService.GetTotalAdvancesForEmployeeFirms(requests, monthKey)).ConfigureAwait(true);
            var shown = entries.Select(entry => entry.Advance).ToList();
            await ApplyAdvanceSumsToEntriesAsync(entries, year, month).ConfigureAwait(true);
            var changed = entries.Where((entry, i) => entry.Advance != shown[i]).ToList();
            var text = L("FinAdvanceChangedBeforePay") ?? "The advance has just changed: {0}. Check the sum and press again.";
            if (changed.Count == 0)
            {
                // The same once more in the moment of writing, when nobody can add one in between.
                var people = entries.GroupBy(KeyOfEntry).ToDictionary(group => group.Key, group => group.First().DisplayName);
                return (true, () =>
                {
                    var now = _financeService.GetTotalAdvancesForEmployeeFirms(requests, monthKey);
                    var other = requests.Where(request => now.GetValueOrDefault(request.requestKey) != seen.GetValueOrDefault(request.requestKey)).ToList();
                    if (other.Count > 0)
                        throw new AdvanceChangedElsewhereException(string.Format(text, string.Join(", ", other.Take(3).Select(request => people[request.requestKey]))));
                });
            }

            foreach (var entry in changed)
                _dirtySalaryEntryKeys.Add(KeyOfEntry(entry));
            IsDirty = true;
            var names = string.Join(", ", changed.Take(3).Select(entry => entry.DisplayName)) + (changed.Count > 3 ? $" +{changed.Count - 3}" : string.Empty);
            _paidRefusal = string.Format(text, names);
            return (false, null);
        }

        /// <summary>False when somebody else has just paid the person and this screen does not show it yet: then nothing is changed.</summary>
        private bool ChangeAdvance(SalaryEntry? shown, Action change)
        {
            if (!ReadsAdvancesBeforePaying || shown == null || shown.IsPaid)
            {
                change();
                return true;
            }
            if (_financeService.TryChangeAdvance(shown, _selectedYear, _selectedMonth, change))
                return true;

            StatusMessage = string.Format(L("FinPaidBeforeAdvance") ?? "{0} has just been paid on another device. The advance was not changed.", shown.DisplayName);
            ToastService.Instance.Warning(StatusMessage);
            AskForRowRefresh(rows: true);
            return false;
        }

        /// <summary>The others see a new or deleted advance without waiting until the month is saved here.</summary>
        private void TellAdvanceChanged(string employeeName, string firmName)
        {
            if (ServerWorkspace.IsActive)
                _syncEventService.PublishSalaryEntryChanged(_selectedYear, _selectedMonth, new SalaryEntry { FullName = employeeName, FirmName = firmName });
        }

        private void AskForRowRefresh(bool rows)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(() => AskForRowRefresh(rows));
                return;
            }

            _refreshWanted = true;
            _refreshRowsWanted |= rows;
            if (_refreshRunning || _refreshStopped)
                return;
            _refreshRunning = true;
            _ = RunRowRefreshAsync();
        }

        private async Task RunRowRefreshAsync()
        {
            try
            {
                var tries = 0;
                var delay = RowRefreshDelay;
                while (_refreshWanted && !_refreshStopped)
                {
                    // Several changes in a row are read once.
                    await Task.Delay(delay);
                    var rows = _refreshRowsWanted;
                    _refreshWanted = _refreshRowsWanted = false;

                    RefreshResult result;
                    try
                    {
                        result = _refreshStopped ? RefreshResult.Done : await RefreshChangedRowsAsync(rows);
                    }
                    catch (Exception ex)
                    {
                        LoggingService.LogWarning("SalaryViewModel.RowRefresh", ex.Message);
                        result = RefreshResult.Failed;
                    }

                    if (result == RefreshResult.Done)
                    {
                        tries = 0;
                        delay = RowRefreshDelay;
                        continue;
                    }

                    // What is on the screen stays until the new data can be read.
                    delay = result == RefreshResult.Failed ? RowRefreshRetryDelay : RowRefreshDelay;
                    if (result == RefreshResult.Failed && ++tries >= RowRefreshTries)
                    {
                        tries = 0;
                        delay = RowRefreshDelay;
                        continue;
                    }

                    _refreshWanted = true;
                    _refreshRowsWanted |= rows;
                }
            }
            finally
            {
                _refreshRunning = false;
            }
        }

        private bool IsSavingFinances
            => _saveReportGate.CurrentCount == 0 || _paidPersistGate.CurrentCount == 0 || _expenseSaveGate.CurrentCount == 0;

        private async Task<RefreshResult> RefreshChangedRowsAsync(bool withRows)
        {
            if (IsLoading || IsSavingFinances)
                return RefreshResult.Again;

            var year = _selectedYear;
            var month = _selectedMonth;
            if (!_hasLoadedReport || _loadedReportYear != year || _loadedReportMonth != month)
                return RefreshResult.Done;

            var loadVersion = Volatile.Read(ref _loadReportVersion);
            var advanceVersion = Volatile.Read(ref _advanceRefreshVersion);
            var expenseVersion = _expenseVersion;
            var columns = ActiveCustomFields.ToList();
            var savedAt = new Dictionary<SalaryEntry, string>();
            List<SalaryEntry>? fresh = null;

            if (withRows)
            {
                foreach (var entry in Entries)
                    savedAt[entry] = entry.UpdatedAt;

                var companies = GetVisibleAccessibleCompanies(year, month);
                var monthEnd = new DateTime(year, month, 1).AddMonths(1).AddDays(-1);
                var built = await Task.Run(() =>
                {
                    _financeService.InvalidatePaymentsCache(year, month);
                    var result = BuildEntriesBackground(columns, year, month, monthEnd, companies, BuildEmployeesSnapshot(companies));
                    foreach (var entry in result.entries)
                    {
                        entry.IsFinished = !result.activeFoldersByFirm.TryGetValue(entry.FirmName, out var active)
                                           || !active.Contains(NormalizeEmployeePath(entry.EmployeeFolder));
                    }
                    return result;
                });
                if (!built.timing.IsComplete)
                    return RefreshResult.Failed;

                fresh = built.entries;
                await ApplyAdvanceSumsToEntriesAsync(fresh, year, month);
            }

            // Read last and fails loudly: a connection that broke in between never empties the table.
            var firms = (fresh ?? Entries.ToList()).Select(entry => entry.FirmName).Distinct().ToList();
            var (expenses, columnsNow) = await Task.Run(() => (
                _financeService.MonthPaymentsService.ReadFirmExpenses(year, month),
                firms.Count > 0 ? _financeService.GetActiveFields(firms) : _financeService.GetCustomFields()));

            if (_refreshStopped || year != _selectedYear || month != _selectedMonth)
                return RefreshResult.Done;
            if (IsLoading || IsSavingFinances
                || loadVersion != Volatile.Read(ref _loadReportVersion)
                || advanceVersion != Volatile.Read(ref _advanceRefreshVersion)
                || expenseVersion != _expenseVersion)
            {
                return RefreshResult.Again;
            }

            if (fresh != null)
            {
                var changes = SalaryRowChanges.Compare(Entries, fresh, KeyOfEntry);
                if (changes == null || !SalaryRowChanges.SameColumns(columns, columnsNow))
                {
                    if (HasOwnUnsavedRows())
                    {
                        _deferredFullLoad = true;
                        DeferSalarySyncReload(year, month, L("FinRowsWaiting") ?? "There is newer data. The row you are changing is left alone.");
                    }
                    else
                    {
                        await LoadReportAsync();
                    }
                    return RefreshResult.Done;
                }

                if (!ApplyRowChanges(changes, savedAt, year, month))
                    return RefreshResult.Again;
            }

            ApplyFreshExpenses(expenses);
            return RefreshResult.Done;
        }

        private static string KeyOfEntry(SalaryEntry entry) => BuildEmployeeFirmKey(entry.EmployeeId, entry.EmployeeFolder, entry.FirmName);

        /// <summary>
        /// Something typed here and not saved yet. A row that waits only because its advance was counted again is not that:
        /// it can safely be replaced, the advance is counted for the new one too.
        /// </summary>
        private bool HasOwnUnsavedRows()
            => !string.IsNullOrWhiteSpace(_editingSalaryEntryKey) || EntriesHaveSnapshotChanges(Entries);

        private bool IsRowInUse(SalaryEntry entry)
        {
            var key = KeyOfEntry(entry);
            return string.Equals(_editingSalaryEntryKey, key, StringComparison.OrdinalIgnoreCase)
                   || (_originalEntrySnapshots.TryGetValue(key, out var snapshot) && !snapshot.Matches(entry));
        }

        /// <summary>False when a row was saved here while the new data was being read: then it has to be read again.</summary>
        private bool ApplyRowChanges(SalaryRowChanges changes, Dictionary<SalaryEntry, string> savedAt, int year, int month)
        {
            if (changes.IsEmpty)
                return true;

            var current = true;
            var waiting = false;
            var pointAt = new List<SalaryEntry>();
            var removed = 0;
            var firmsBefore = Entries.Select(entry => entry.FirmName).ToHashSet();

            _suppressPaidAutoSave = true;
            _suppressEntryChangeTracking = true;
            try
            {
                foreach (var (shown, fresh) in changes.Changed)
                {
                    if (IsRowInUse(shown))
                    {
                        waiting = true;
                        continue;
                    }
                    if (!savedAt.TryGetValue(shown, out var then) || then != shown.UpdatedAt)
                    {
                        current = false;
                        continue;
                    }

                    if (!SalaryRowChanges.LooksSame(shown, fresh))
                        pointAt.Add(shown);
                    CopySalaryEntry(shown, fresh);
                    shown.IsFinished = fresh.IsFinished;
                    shown.CanEditSalary = CanEditSalaryEntry(shown);
                    shown.NotifyReplaced();
                    RememberRow(shown);
                }

                // The table does not like rows coming and going while a cell is being typed into.
                if (!string.IsNullOrWhiteSpace(_editingSalaryEntryKey) && changes.Added.Count + changes.Removed.Count > 0)
                {
                    waiting = true;
                }
                else
                {
                    foreach (var entry in changes.Removed)
                    {
                        if (IsRowInUse(entry))
                        {
                            waiting = true;
                            continue;
                        }

                        var key = KeyOfEntry(entry);
                        entry.PropertyChanged -= OnEntryChanged;
                        Entries.Remove(entry);
                        _originalNotes.Remove(key);
                        _originalEntrySnapshots.Remove(key);
                        _dirtySalaryEntryKeys.Remove(key);
                        removed++;
                    }

                    foreach (var (entry, afterKey) in changes.Added)
                    {
                        entry.CanEditSalary = CanEditSalaryEntry(entry);
                        entry.PropertyChanged += OnEntryChanged;
                        var before = afterKey == null ? null : Entries.FirstOrDefault(other => string.Equals(KeyOfEntry(other), afterKey, StringComparison.OrdinalIgnoreCase));
                        Entries.Insert(before == null ? 0 : Entries.IndexOf(before) + 1, entry);
                        RememberRow(entry);
                        pointAt.Add(entry);
                    }
                }
            }
            finally
            {
                _suppressPaidAutoSave = false;
                _suppressEntryChangeTracking = false;
            }

            IsDirty = _dirtySalaryEntryKeys.Count > 0 || EntriesHaveSnapshotChanges(Entries);
            if (!firmsBefore.SetEquals(Entries.Select(entry => entry.FirmName)))
                RebuildFirmFilter();
            RecalcTotals();

            if (waiting)
                DeferSalarySyncReload(year, month, L("FinRowsWaiting") ?? "There is newer data. The row you are changing is left alone.");
            else if (pointAt.Count + removed > 0)
                StatusMessage = string.Format(L("FinRowsRefreshed") ?? "Updated from another device: {0}",
                    pointAt.Count == 1 && removed == 0
                        ? pointAt[0].DisplayName
                        : string.Format(L("FinRowsRefreshedMany") ?? "rows: {0}", pointAt.Count + removed));

            if (pointAt.Count > 0)
                RowsRefreshed?.Invoke(pointAt);
            return current;
        }

        /// <summary>The row is as the server has it. The same as after loading the whole month.</summary>
        private void RememberRow(SalaryEntry entry)
        {
            var key = KeyOfEntry(entry);
            _originalNotes[key] = entry.Note;
            _originalEntrySnapshots[key] = SalaryEntrySnapshot.From(entry);
            if (!IsSalaryReadOnly && entry.NetSalary != entry.SavedNetSalary)
                _dirtySalaryEntryKeys.Add(key);
            else
                _dirtySalaryEntryKeys.Remove(key);
        }

        private void ApplyFreshExpenses(List<FirmExpense> all)
        {
            // Not under somebody's hands: after the edit ends they are read again.
            if (ExpenseGroups.SelectMany(group => group.Rows).Any(row => row.IsEditing))
            {
                _expensesWaiting = true;
                return;
            }

            _expensesWaiting = false;
            var fresh = ExpensesToShow(all);
            var changed = SalaryRowChanges.CompareExpenses(FirmExpenses, fresh);
            if (changed == null)
                return;

            ShowExpenses(fresh, reloadSuggestions: false);
            if (changed.Count > 0)
                ExpensesRefreshed?.Invoke(changed);
        }

        private void AfterExpenseEdit()
        {
            if (_expensesWaiting)
                AskForRowRefresh(rows: false);
        }

        /// <summary>After a save or a deletion of an expense: tells the others, or shows what they have changed in the meantime.</summary>
        private void AfterExpenseSaved(FirmExpense expense)
        {
            if (!ServerWorkspace.IsActive)
                return;

            if (string.IsNullOrWhiteSpace(_financeService.LastSalaryConflictMessage))
            {
                _syncEventService.PublishExpensesChanged(expense.Year, expense.Month, expense.FirmName);
                return;
            }

            ToastService.Instance.Warning(_financeService.LastSalaryConflictMessage);
            AskForRowRefresh(rows: false);
        }

        /// <summary>The server did not get the expense: the screen must not look as if it did.</summary>
        private void ExpenseNotSaved(FirmExpense? expense)
        {
            if (!ServerWorkspace.IsActive)
                return;

            if (expense?.Stored is { } stored)
            {
                expense.PropertyChanged -= OnExpenseChanged;
                expense.Name = stored.Name;
                expense.Amount = stored.Amount;
                expense.PropertyChanged += OnExpenseChanged;
            }

            StatusMessage = L("FinExpenseNotSaved") ?? "The expense was not saved.";
            ToastService.Instance.Warning(StatusMessage);
        }
    }
}
