using System;
using System.Collections.Generic;
using System.Linq;
using Win11DesktopApp.EmployeeModels;

namespace Win11DesktopApp.Services
{
    /// <summary>
    /// The own signed documents of a person end together with the work: in the archive they are finished, and after
    /// the return they stay finished, because new ones are signed. The passport, the visa and the like are not touched.
    /// Used by the program and by the server.
    /// </summary>
    internal static class CustomDocumentValidity
    {
        // The names under which "remind me later" keeps the passport and the like.
        private static readonly string[] CoreNames = ["Паспорт", "Віза", "Страховка", "Дозвіл на роботу"];

        /// <summary>The file and its dates stay, but nobody is reminded of the term.</summary>
        public static bool IsFinished(CustomSignedDocument document, bool isArchived, IEnumerable<FirmHistoryEntry>? firmHistory)
        {
            if (document.IsClosed || isArchived)
                return true;
            if (!string.IsNullOrWhiteSpace(document.WatchedSince))
                return false;

            // People who came back before the documents were closed at the return: what was signed before the work ended is over.
            if (DateParsingHelper.TryParseDate(document.SignDate) is not { } signed)
                return false;
            var firm = document.FirmName?.Trim() ?? string.Empty;
            return (firmHistory ?? [])
                .Where(entry => firm.Length == 0 || string.Equals(entry.FirmName?.Trim(), firm, StringComparison.OrdinalIgnoreCase))
                .Any(entry => DateParsingHelper.TryParseDate(entry.EndDate) is { } end && signed.Date < end.Date);
        }

        /// <summary>The last day of the term has passed; on that day itself the document is still valid.</summary>
        public static bool IsExpired(CustomSignedDocument document, DateTime today) =>
            DateParsingHelper.TryParseDate(document.ExpiryDate) is { } end && end.Date < today.Date;

        /// <summary>
        /// The newest document with this name when none of them is valid any more: then a new one has to be signed.
        /// Null when a valid one is there, or none has this name.
        /// </summary>
        public static CustomSignedDocument? OverWithoutNew(IEnumerable<CustomSignedDocument> documents, string name)
        {
            var same = documents
                .Where(document => string.Equals(document.Name?.Trim(), name.Trim(), StringComparison.CurrentCultureIgnoreCase))
                .ToList();
            return same.Any(document => !document.IsOver)
                ? null
                : same.MaxBy(document => DateParsingHelper.TryParseDate(document.ExpiryDate) ?? DateParsingHelper.TryParseDate(document.SignDate) ?? DateTime.MinValue);
        }

        /// <summary>The person comes back from the archive. Not for an undo: there everything stays as it was.</summary>
        public static void CloseAll(EmployeeData data)
        {
            foreach (var document in data.CustomDocuments ?? [])
            {
                document.IsClosed = true;
                // Else a new contract with the same name would be silent until that day.
                if (!string.IsNullOrEmpty(document.Name) && !CoreNames.Contains(document.Name))
                    data.IgnoredDocuments?.Remove(document.Name);
            }
        }

        /// <summary>The return is taken back: the documents that were there before it are again as they were.</summary>
        public static void PutBack(EmployeeData current, EmployeeData before)
        {
            foreach (var old in before.CustomDocuments ?? [])
            {
                if (current.CustomDocuments?.FirstOrDefault(item => item.Id == old.Id) is not { } document)
                    continue;
                document.IsClosed = old.IsClosed;
                document.WatchedSince = old.WatchedSince;
                if (!string.IsNullOrEmpty(old.Name) && before.IgnoredDocuments != null && before.IgnoredDocuments.TryGetValue(old.Name, out var until))
                    (current.IgnoredDocuments ??= []).TryAdd(old.Name, until);
            }
        }
    }
}
