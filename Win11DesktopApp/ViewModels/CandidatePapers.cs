using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Win11DesktopApp.Models;
using Win11DesktopApp.Services;
using Win11DesktopApp.Views;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>A picture that belongs to the candidate. Path: the file that is shown; IsNew: chosen here and not saved yet.</summary>
    public sealed record CandidatePaper(string Kind, string Name, string Path, bool IsNew);

    /// <summary>A paper that can still be added.</summary>
    public sealed record CandidatePaperChoice(string Kind, string Name);

    /// <summary>
    /// The additional documents of a candidate: only pictures, nothing is read from them. They are written to the folder when the candidate is saved.
    /// </summary>
    public sealed class CandidatePapers : ViewModelBase
    {
        private readonly CandidateFiles _saved;
        private readonly Func<string, string?> _pick;
        private readonly Func<string, string?> _edit;

        public ObservableCollection<CandidatePaper> Items { get; } = new();
        public ObservableCollection<CandidatePaperChoice> Choices { get; } = new();
        public bool HasItems => Items.Count > 0;
        public bool HasChoices => Choices.Count > 0;

        public ICommand AddCommand { get; }
        public ICommand EditCommand { get; }
        public ICommand RemoveCommand { get; }
        public ICommand OpenCommand { get; }

        /// <param name="folder">Of the candidate who is there; empty for a new one.</param>
        /// <param name="pick">Asks for a picture of this name and gives a copy of it that can be changed; null when nothing was chosen.</param>
        /// <param name="edit">Opens the editor and gives the finished picture; null when the picture stays as it is.</param>
        public CandidatePapers(CandidateFiles saved, string folder, Func<string, string?> pick, Func<string, string?> edit)
        {
            _saved = saved;
            _pick = pick;
            _edit = edit;
            foreach (var kind in CandidateFiles.Papers)
            {
                var file = saved.NameOf(kind);
                if (!string.IsNullOrEmpty(file) && !string.IsNullOrEmpty(folder) && File.Exists(Path.Combine(folder, file)))
                    Items.Add(new CandidatePaper(kind, NameOf(kind), Path.Combine(folder, file), false));
            }

            AddCommand = new RelayCommand(o => Add(o as string));
            EditCommand = new RelayCommand(o => Edit(o as CandidatePaper));
            RemoveCommand = new RelayCommand(o => Remove(o as CandidatePaper));
            OpenCommand = new RelayCommand(o =>
            {
                if (o is CandidatePaper paper && File.Exists(paper.Path))
                    ServerExplorer.OpenFile(paper.Path);
            });
            Refresh();
        }

        /// <summary>What has to be done in the folder: the new pictures, and an empty path for what was taken away.</summary>
        public IReadOnlyDictionary<string, string> Changes()
        {
            var changes = new Dictionary<string, string>();
            foreach (var kind in CandidateFiles.Papers)
            {
                var item = Items.FirstOrDefault(paper => paper.Kind == kind);
                if (item is { IsNew: true })
                    changes[kind] = item.Path;
                else if (item == null && !string.IsNullOrEmpty(_saved.NameOf(kind)))
                    changes[kind] = string.Empty;
            }
            return changes;
        }

        private void Add(string? kind)
        {
            if (kind == null || Choices.All(choice => choice.Kind != kind) || _pick(NameOf(kind)) is not { } picture)
                return;
            Items.Add(new CandidatePaper(kind, NameOf(kind), _edit(picture) ?? picture, true));
            Refresh();
        }

        private void Edit(CandidatePaper? paper)
        {
            var index = paper == null ? -1 : Items.IndexOf(paper);
            if (index < 0 || _edit(paper!.Path) is not { } picture)
                return;
            Items[index] = paper with { Path = picture, IsNew = true };
        }

        private void Remove(CandidatePaper? paper)
        {
            if (paper != null && Items.Remove(paper))
                Refresh();
        }

        private void Refresh()
        {
            var ordered = CandidateFiles.Papers.SelectMany(kind => Items.Where(paper => paper.Kind == kind)).ToList();
            for (var index = 0; index < ordered.Count; index++)
                Items.Move(Items.IndexOf(ordered[index]), index);

            // A second side is one only: of a passport or of a card.
            var hasSecondSide = Items.Any(paper => CandidateFiles.IsSecondSide(paper.Kind));
            Choices.Clear();
            foreach (var kind in CandidateFiles.Papers.Where(kind => Items.All(paper => paper.Kind != kind) && !(hasSecondSide && CandidateFiles.IsSecondSide(kind))))
                Choices.Add(new CandidatePaperChoice(kind, NameOf(kind)));
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(HasChoices));
        }

        private static string NameOf(string kind) => Res("CandPaper" + kind);

        // ===== the usual windows of the program =====

        public static string? PickPicture(EmployeeService employees, string tempFolder, string title)
        {
            var dialog = new OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.heic;*.bmp", Title = title };
            if (dialog.ShowDialog() != true)
                return null;
            var picture = employees.PrepareTempDocument(dialog.FileName, tempFolder, $"paper_{Guid.NewGuid():N}").ImagePath;
            if (!string.IsNullOrEmpty(picture) && File.Exists(picture))
                return picture;
            AppMessageBox.Show(Res("MsgOpenFileFail"), Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }

        public static string? EditPicture(string tempFolder, string path)
        {
            try
            {
                var editor = new ImageEditorWindow(path);
                if (editor.LoadFailed)
                    return null;
                editor.Owner = Application.Current.MainWindow;
                editor.ShowDialog();
                if (!editor.Saved || string.IsNullOrEmpty(editor.ResultPath) || !File.Exists(editor.ResultPath))
                    return null;
                var picture = Path.Combine(tempFolder, $"paper_{Guid.NewGuid():N}{Path.GetExtension(editor.ResultPath)}");
                SafeFileService.CopyFile(editor.ResultPath, picture);
                SafeFileService.DeleteFile(editor.ResultPath);
                return picture;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("CandidatePapers.EditPicture", ex);
                AppMessageBox.Show(string.Format(Res("MsgEditorOpenError"), ex.Message), Res("TitleError"), MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
    }
}
