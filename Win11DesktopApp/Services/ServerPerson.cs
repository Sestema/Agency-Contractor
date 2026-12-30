using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// Who signed in with an own login and what the owner opened for them. The owner has none of this and may do everything.
    /// The program only hides what is closed; the server and its database refuse it by themselves.
    /// </summary>
    /// <param name="IsLimited">Only some of the firms are open.</param>
    /// <param name="Access">Another text after the owner has changed something.</param>
    /// <param name="HasAi">May use the AI, and the server has the key of the owner for it.</param>
    public sealed record ServerPerson(int Id, string Name, string[] Rights, bool IsLimited, string Access, bool HasAi = false)
    {
        // The same words on the server (PhonePeople).
        public const string People = "people.see", Documents = "people.files", AddPeople = "people.add", EditPeople = "people.edit", ReplaceDocuments = "people.replace", Archive = "people.archive",
            Pay = "finance.pay", Rates = "finance.rates", Costs = "finance.costs", ChangePay = "finance.change", Candidates = "candidates.see", AddCandidates = "candidates.add",
            Vacancies = "vacancies.see", AddVacancies = "vacancies.add", UseAi = "ai", Send = "files.send", ChangeInvoices = "invoices.change", ChangeTemplates = "templates.change", Delete = "delete",
            // Only for a phone: here the advances belong to ChangePay, and a candidate is deleted with Delete.
            AddAdvances = "finance.advance", DeleteCandidates = "candidates.delete", SeeErrors = "errors.see", AllTasks = "tasks.all";

        private const string ChangeCard = EditPeople + "|" + ReplaceDocuments, MakeDocument = EditPeople + " " + Documents + " " + Rates, ChangeMoney = Pay + " " + Rates + " " + ChangePay;

        /// <summary>All the words are needed; of "one|other" one is enough.</summary>
        public bool Can(string needed) => needed.Split(' ').All(one => one.Split('|').Any(right => Rights.Contains(right)));

        /// <summary>By the names the program gives its actions. A name that is not here stays with the owner.</summary>
        private static readonly Dictionary<string, string> Actions = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Додати працівника"] = AddPeople, ["Зберегти працівника"] = AddPeople,
            ["Редагувати працівника"] = ChangeCard, ["Редагувати профіль працівника"] = ChangeCard, ["Зберегти профіль працівника"] = ChangeCard,
            ["Додати підписаний документ"] = ChangeCard, ["Редагувати підписаний документ"] = ChangeCard, ["Видалити підписаний документ"] = ChangeCard,
            ["Продовжити документ"] = ChangeCard, ["Оновити документ працівника"] = ChangeCard, ["Відновити дійсність документа"] = ChangeCard, ["Завершити дійсність документа"] = ChangeCard,
            ["Редагувати пакет документів"] = ChangeCard, ["Зберегти пакет документів"] = ChangeCard,
            ["Генерація документа"] = MakeDocument, ["Пакетна генерація документів"] = MakeDocument,
            ["Архівувати працівника"] = Archive, ["відновити працівника з архіву"] = Archive, ["підтвердити відновлення працівника"] = Archive,
            ["Видалити працівника"] = Delete, ["Видалити запис з історії працівника"] = Delete + " " + Documents + " " + Rates,
            ["Експорт документів працівника в PDF"] = Documents, ["Експорт профілю в PDF"] = People, ["Експорт працівників в Excel"] = People, ["DetGenMadeSave"] = Documents,
            ["Додати кандидата"] = AddCandidates, ["Зберегти кандидата"] = AddCandidates,
            ["VacEditorNewTitle"] = AddVacancies, ["VacDelete"] = AddVacancies + " " + Delete,
            ["створити наступний місяць зарплат"] = ChangeMoney, ["зберегти зарплатний звіт"] = ChangeMoney, ["додати аванс"] = ChangeMoney, ["підтвердити аванс"] = ChangeMoney, ["видалити аванс"] = ChangeMoney,
            ["позначити зарплати як оплачені"] = ChangeMoney, ["зняти позначку оплати зарплат"] = ChangeMoney,
            ["додати витрату"] = Costs + " " + ChangePay, ["видалити витрату"] = Costs + " " + ChangePay, ["зберегти витрати"] = Costs + " " + ChangePay,
            ["друкувати QR"] = Pay, ["експортувати зарплатний звіт"] = Pay, ["згенерувати PDF для підписів"] = Pay,
            ["відкрити експорт звіту"] = People, ["експортувати звіт в Excel"] = People, ["експортувати звіт в PDF"] = People,
            ["InvoicesSaveDocumentPolicyName"] = ChangeInvoices, ["Створити документ Фактур"] = ChangeInvoices, ["Сформувати PDF Фактур"] = ChangeInvoices, ["Скопіювати документ Фактур"] = ChangeInvoices,
            ["Повернути документ Фактур з кошика"] = ChangeInvoices, ["Перемістити документ Фактур у кошик"] = ChangeInvoices + " " + Delete, ["Видалити документ Фактур з кошика назавжди"] = ChangeInvoices + " " + Delete,
        };
        // Everything about templates is one right.
        private static readonly string[] TemplateWords = ["шаблон"];

        internal static string? NeededFor(string action) => Actions.TryGetValue(action, out var needed) ? needed
            : TemplateWords.Any(word => action.Contains(word, StringComparison.OrdinalIgnoreCase)) || action.Contains("PDF-поля", StringComparison.OrdinalIgnoreCase) ? ChangeTemplates : null;

        /// <param name="nameOf">The program gives some actions by their text in the chosen language; this is the text of a key.</param>
        public bool MayDo(string action, Func<string, string>? nameOf = null)
        {
            var needed = NeededFor(action);
            if (needed == null && nameOf != null)
                needed = Actions.FirstOrDefault(item => char.IsAsciiLetterUpper(item.Key[0]) && string.Equals(nameOf(item.Key), action, StringComparison.OrdinalIgnoreCase)).Value;
            return needed != null && Can(needed);
        }

        /// <summary>The parts of the program, by the names of the cards on the home page.</summary>
        public bool Sees(string part) => part switch
        {
            "dashboard" or "employees" or "problems" or "archive" or "report" or "activitylog" => Can(People),
            "templates" => Can(Documents + "|" + ChangeTemplates),
            "finances" => Can(Pay + " " + Rates),
            "recentlydeleted" => Can(People + " " + Delete),
            "candidates" => Can(Candidates),
            "vacancies" => Can(Vacancies),
            "aichat" => Can(UseAi + " " + People),
            _ => true, // the invoices are open to everybody
        };
    }

    /// <summary>The cards of the open firms. The table with all of them is closed to a person, and only the owner changes them.</summary>
    public sealed class ServerFirmsStorage(ServerSession session) : ICoreDatabaseStorage
    {
        public string DatabasePath => "server/firms";
        public bool Exists => true;
        public DatabaseRoot? LoadDatabase() => JsonSerializer.Deserialize<DatabaseRoot>(session.Client.GetFirmCards());
        // The windows do not let a person get here. What comes is only the program tidying up what it has read.
        public void SaveDatabase(DatabaseRoot database) => LoggingService.LogInfo("ServerFirmsStorage", "The firms are changed only by the owner.");
        public void UpdateDatabase(Action<DatabaseRoot> change) => LoggingService.LogInfo("ServerFirmsStorage", "The firms are changed only by the owner.");
    }
}
