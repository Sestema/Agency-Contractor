using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>
    /// Which firm the candidate wants, the position that comes from it, and from which day they can start. All of it may stay empty.
    /// </summary>
    public sealed class CandidateWishes : ViewModelBase
    {
        private readonly CandidateData _data;
        private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _firmPositions;
        private readonly IReadOnlyList<string> _usualPositions;

        /// <param name="firms">The firms that can be chosen, with the positions of their cards.</param>
        /// <param name="usualPositions">What is offered as long as no firm is chosen.</param>
        public CandidateWishes(CandidateData data, IReadOnlyDictionary<string, IReadOnlyList<string>> firms, IEnumerable<string> usualPositions)
        {
            _data = data;
            _firmPositions = firms;
            _usualPositions = usualPositions.ToList();
            AnyFirm = Res("CandAny");
            Firms.Add(AnyFirm);
            foreach (var firm in firms.Keys.OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase))
                Firms.Add(firm);
            // A firm that is hidden meanwhile stays until somebody chooses another one.
            if (HasFirm && !Firms.Contains(data.DesiredFirm))
            {
                if (Firms.Skip(1).FirstOrDefault(firm => string.Equals(firm, data.DesiredFirm, StringComparison.OrdinalIgnoreCase)) is { } known)
                    data.DesiredFirm = known;
                else
                    Firms.Insert(1, data.DesiredFirm);
            }
            ClearDateCommand = new RelayCommand(o => AvailableFrom = null);
            RefreshPositions();
        }

        private string AnyFirm { get; }
        public ObservableCollection<string> Firms { get; } = new();
        public ObservableCollection<string> Positions { get; } = new();
        public ICommand ClearDateCommand { get; }

        private bool HasFirm => !string.IsNullOrWhiteSpace(_data.DesiredFirm);

        public string Firm
        {
            get => HasFirm ? _data.DesiredFirm : AnyFirm;
            set
            {
                var firm = value == null || value == AnyFirm ? string.Empty : value;
                if (firm == _data.DesiredFirm)
                    return;
                _data.DesiredFirm = firm;
                var position = _data.DesiredPosition;
                RefreshPositions();
                // The position is one of this firm. A firm without any in its card says nothing about it.
                if (HasFirm && Positions.Count > 0)
                    position = Positions.FirstOrDefault(own => string.Equals(own, position?.Trim(), StringComparison.CurrentCultureIgnoreCase))
                        ?? (Positions.Count == 1 ? Positions[0] : string.Empty);
                _data.DesiredPosition = position ?? string.Empty;
                OnPropertyChanged(nameof(Firm));
                OnPropertyChanged(nameof(Position));
                OnPropertyChanged(nameof(PositionsHint));
            }
        }

        public string Position
        {
            get => _data.DesiredPosition;
            set
            {
                if (_isRefreshing || value == _data.DesiredPosition)
                    return;
                _data.DesiredPosition = value ?? string.Empty;
                OnPropertyChanged(nameof(Position));
            }
        }

        public string PositionsHint => HasFirm && Positions.Count > 0 ? string.Format(Res("CandFirmPositionsFmt"), _data.DesiredFirm) : string.Empty;

        public DateTime? AvailableFrom
        {
            get => ReadDate(_data.AvailableFrom);
            set
            {
                _data.AvailableFrom = value?.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? string.Empty;
                OnPropertyChanged(nameof(AvailableFrom));
                OnPropertyChanged(nameof(HasDate));
            }
        }

        public bool HasDate => AvailableFrom != null;

        // The box of the positions empties its text while its list changes: that is not what somebody has written.
        private bool _isRefreshing;
        private void RefreshPositions()
        {
            _isRefreshing = true;
            Positions.Clear();
            foreach (var position in HasFirm ? _firmPositions.GetValueOrDefault(_data.DesiredFirm) ?? [] : _usualPositions)
                Positions.Add(position);
            _isRefreshing = false;
        }

        internal static DateTime? ReadDate(string? text) =>
            DateTime.TryParseExact(text?.Trim(), ["dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

        /// <summary>For the list: "Alfa s.r.o. · з 11.01.2027"; empty when nothing is wished.</summary>
        public static string Summary(string? firm, string? from, DateTime today)
        {
            var date = ReadDate(from);
            var when = date == null ? string.Empty : date <= today.Date ? Res("CandCanAlready") : string.Format(Res("CandFromFmt"), date.Value.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture));
            return string.Join(" · ", new[] { firm?.Trim() ?? string.Empty, when }.Where(part => part.Length > 0));
        }

        /// <summary>The firms of the program that are not hidden, with the positions of their cards.</summary>
        public static Dictionary<string, IReadOnlyList<string>> FirmsOf(CompanyService companies)
        {
            var firms = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var company in companies.Companies)
                if (!string.IsNullOrWhiteSpace(company.Name) && companies.IsCompanyVisible(company))
                    firms.TryAdd(company.Name, (company.Positions ?? new()).Select(position => position.Title?.Trim() ?? string.Empty)
                        .Where(title => title.Length > 0).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList());
            return firms;
        }
    }
}
