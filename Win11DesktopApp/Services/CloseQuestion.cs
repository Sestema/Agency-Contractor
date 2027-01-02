using System;
using System.Threading.Tasks;
using System.Windows;
using Win11DesktopApp.ViewModels;

namespace Win11DesktopApp.Services
{
    public enum CloseAnswer { Stay, Discard, Save }

    /// <summary>Asked when a person closes the program: hours in «Finance» and an unfinished new employee must not vanish silently.</summary>
    /// <param name="ask">The text and whether it can be saved. Shown only when something would be lost.</param>
    /// <param name="tellNotSaved">Why the program stayed open.</param>
    public sealed class CloseQuestion(Func<string, bool, CloseAnswer> ask, Action<string> tellNotSaved)
    {
        private bool _isSaving;

        /// <param name="close">Closes the program once more after a good save; then it is asked again only if something new was typed.</param>
        public bool MayClose(object? page, Action close)
        {
            if (_isSaving)
                return false;
            switch (page)
            {
                case SalaryViewModel { HasTypedChanges: true } salary:
                    var answer = ask(string.Format(Res("CloseAskSalaryFmt"), salary.MonthName), true);
                    if (answer == CloseAnswer.Save)
                        _ = SaveAndCloseAsync(salary, close);
                    return answer == CloseAnswer.Discard;
                case EmployeesViewModel { IsAddEmployeeDialogOpen: true, AddEmployeeVm: { } wizard } when wizard.HasUnsavedData():
                    return ask(Res("CloseAskNewEmployee"), false) == CloseAnswer.Discard;
                default:
                    return true;
            }
        }

        private async Task SaveAndCloseAsync(SalaryViewModel salary, Action close)
        {
            _isSaving = true;
            var saved = false;
            var reason = string.Empty;
            try
            {
                saved = await salary.PersistUnsavedSalaryChangesAsync();
                reason = salary.StatusMessage;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("CloseQuestion.SaveAndClose", ex);
                reason = ex.Message;
            }
            finally
            {
                _isSaving = false;
            }
            if (saved)
                close();
            else
                tellNotSaved($"{Res("CloseNotSaved")}\n{reason}".TrimEnd());
        }

        private static string Res(string key) => Application.Current?.TryFindResource(key) as string ?? key;
    }
}
