using System;
using System.Collections.Generic;
using System.Linq;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>
    /// A box that can be ticked, with others under it. The one above shows what is below: ticked when everything is, a dash when only a part.
    /// </summary>
    public sealed class PhoneTick : ViewModelBase
    {
        private readonly Action _changed;
        private readonly bool _firstIsNeeded;
        private readonly string? _needs;
        private PhoneTick? _parent;
        private bool? _isChosen;
        private bool _isExpanded;

        /// <param name="needs">The box beside it that has to be ticked too: whoever replaces a document sees it.</param>
        /// <param name="firstIsNeeded">The others below make no sense without the first one: nobody can add what they cannot see.</param>
        public PhoneTick(string id, string title, Action changed, bool isChosen = false, IReadOnlyList<PhoneTick>? children = null, string note = "", bool firstIsNeeded = false, string? needs = null)
        {
            (Id, Title, Note, Children, _changed, _firstIsNeeded) = (id, title, note, children ?? [], changed, firstIsNeeded);
            _needs = needs;
            foreach (var child in Children)
                child._parent = this;
            _isChosen = Children.Count > 0 ? OfChildren() : isChosen;
        }

        public string Id { get; }
        public string Title { get; }
        /// <summary>A few quiet words at the end of the row.</summary>
        public string Note { get; }
        public IReadOnlyList<PhoneTick> Children { get; }
        public bool HasChildren => Children.Count > 0;
        public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

        /// <summary>The lowest boxes.</summary>
        public IEnumerable<PhoneTick> Leaves => HasChildren ? Children.SelectMany(child => child.Leaves) : [this];

        /// <summary>Null: only a part of what is below. A click on such a box ticks everything.</summary>
        public bool? IsChosen
        {
            get => _isChosen;
            set
            {
                Put(_isChosen == null || value == true);
                KeepNeeded();
                for (var above = _parent; above != null; above = above._parent)
                    above.Show(above.OfChildren());
                _changed();
            }
        }

        /// <summary>For a whole set of boxes at once, without the rules of a click.</summary>
        public void Choose(Func<string, bool> isChosen)
        {
            if (!HasChildren)
                Show(isChosen(Id));
            else
            {
                foreach (var child in Children)
                    child.Choose(isChosen);
                Show(OfChildren());
            }
        }

        private void Put(bool value)
        {
            foreach (var child in Children)
                child.Put(value);
            Show(value);
        }

        private void KeepNeeded()
        {
            if (_parent is not { _firstIsNeeded: true } parent)
                return;
            var first = parent.Children[0];
            if (this != first && _isChosen == true)
                first.Show(true);
            else if (this == first && _isChosen == false)
                parent.Put(false);
            foreach (var other in parent.Children)
                if (other.Id == _needs && _isChosen == true)
                    other.Show(true);
                else if (other._needs == Id && _isChosen == false)
                    other.Show(false);
        }

        private void Show(bool? value)
        {
            _isChosen = value;
            OnPropertyChanged(nameof(IsChosen)); // also when it is the same: the box itself has already moved on
        }

        private bool? OfChildren() => Children.All(child => child._isChosen == true) ? true : Children.All(child => child._isChosen == false) ? false : null;
    }
}
