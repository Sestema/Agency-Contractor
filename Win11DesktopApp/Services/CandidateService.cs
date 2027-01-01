using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Media.Imaging;
using Win11DesktopApp.Models;

namespace Win11DesktopApp.Services
{
    public class CandidateService
    {
        private readonly FolderService _folderService;
        private static readonly JsonSerializerOptions _json = new() { WriteIndented = true };

        public CandidateService(FolderService folderService)
        {
            _folderService = folderService;
        }

        private string CandidatesRoot => _folderService.GetCandidatesFolder();

        public List<CandidateSummary> GetAll()
        {
            var root = CandidatesRoot;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                return new();

            var result = new List<CandidateSummary>();
            foreach (var folder in Directory.GetDirectories(root))
            {
                var data = LoadData(folder);
                if (data == null) continue;

                var photo = ResolvePhoto(folder, data);
                result.Add(new CandidateSummary
                {
                    FullName = $"{data.FirstName} {data.LastName}",
                    Phone = data.Phone,
                    DesiredPosition = data.DesiredPosition,
                    DesiredFirm = data.DesiredFirm ?? string.Empty,
                    AvailableFrom = data.AvailableFrom ?? string.Empty,
                    LocationPreference = data.LocationPreference,
                    LocationDetails = data.LocationDetails,
                    DateAdded = data.DateAdded,
                    PassportNumber = data.PassportNumber,
                    PassportCountry = data.PassportCountry,
                    PhotoPath = photo,
                    HasPhoto = !string.IsNullOrEmpty(photo),
                    CandidateFolder = folder
                });
            }
            return result;
        }

        public List<string> GetAllPositions()
        {
            return GetAll()
                .Select(c => c.DesiredPosition)
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct()
                .OrderBy(p => p)
                .ToList();
        }

        public CandidateData? LoadData(string candidateFolder)
        {
            try
            {
                var path = Path.Combine(candidateFolder, "candidate.json");
                if (!File.Exists(path)) return null;
                return SafeFileService.ReadJsonOrDefault<CandidateData?>(path, null, _json, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                LoggingService.LogError("CandidateService.LoadData", ex);
                return null;
            }
        }

        /// <summary>Why the server refused the last saving, for the person at the screen; null for another reason.</summary>
        public string? Refusal { get; private set; }

        public bool SaveData(string candidateFolder, CandidateData data)
        {
            Refusal = null;
            try
            {
                // The server makes the folder with the file: an empty one would stay when the card is refused.
                if (!ServerWorkspace.IsServerPath(candidateFolder))
                    Directory.CreateDirectory(candidateFolder);
                var path = Path.Combine(candidateFolder, "candidate.json");
                SafeFileService.WriteJsonAtomic(path, data, _json);
                return true;
            }
            catch (Exception ex)
            {
                Refusal = (ex as ServerRefusedException)?.Message;
                LoggingService.LogError("CandidateService.SaveData", ex);
                return false;
            }
        }

        /// <summary>
        /// Together with the additional documents (CandidatePapers.Changes): a new picture is there before the card says so, and an old one goes after it.
        /// When it fails, the card in the program is as before, and it can be saved again.
        /// </summary>
        public bool SaveData(string candidateFolder, CandidateData data, IReadOnlyDictionary<string, string> papers)
        {
            var before = papers.Keys.ToDictionary(kind => kind, data.Files.NameOf);
            try
            {
                foreach (var (kind, picture) in papers)
                {
                    var name = string.Empty;
                    if (picture.Length > 0)
                    {
                        name = CandidateFiles.BaseNameOf(kind) + Path.GetExtension(picture).ToLowerInvariant();
                        SafeFileService.CopyFile(picture, Path.Combine(candidateFolder, name));
                    }
                    data.Files.Rename(kind, name);
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("CandidateService.SaveData.Papers", ex);
                return Restore();
            }
            if (!SaveData(candidateFolder, data))
                return Restore();

            foreach (var (kind, old) in before)
            {
                if (string.IsNullOrEmpty(old) || string.Equals(old, data.Files.NameOf(kind), StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    SafeFileService.DeleteFile(Path.Combine(candidateFolder, Path.GetFileName(old)));
                }
                catch (Exception ex)
                {
                    LoggingService.LogWarning("CandidateService.SaveData.Papers", $"The old picture stayed: {ex.Message}");
                }
            }
            return true;

            bool Restore()
            {
                foreach (var (kind, name) in before)
                    data.Files.Rename(kind, name);
                return false;
            }
        }

        /// <summary>
        /// Puts a new picture into a saved card. When the card cannot be saved (somebody else changed it), the picture is
        /// not replaced either, and the card in the program is as before.
        /// </summary>
        public bool ReplacePicture(string candidateFolder, CandidateData data, bool isPhoto, string source)
        {
            var before = isPhoto ? data.Files.Photo : data.Files.Passport;
            var name = (isPhoto ? "photo" : "passport") + Path.GetExtension(source);
            var target = Path.Combine(candidateFolder, name);
            var isNew = !File.Exists(target);
            void Name(string value)
            {
                if (isPhoto)
                    data.Files.Photo = value;
                else
                    data.Files.Passport = value;
            }

            try
            {
                if (isNew)
                    SafeFileService.CopyFile(source, target); // the card never names a picture that is not there
                Name(name);
                if (SaveData(candidateFolder, data))
                {
                    if (!isNew)
                        SafeFileService.CopyFile(source, target);
                    return true;
                }
                Name(before);
                if (isNew)
                    SafeFileService.DeleteFile(target);
            }
            catch (Exception ex)
            {
                Name(before);
                LoggingService.LogError("CandidateService.ReplacePicture", ex);
            }
            return false;
        }

        public string SaveNewCandidate(CandidateData data, string? photoPath, string? passportPath, IReadOnlyDictionary<string, string>? papers = null)
        {
            try
            {
                var root = CandidatesRoot;
                if (string.IsNullOrEmpty(root)) return string.Empty;
                Directory.CreateDirectory(root);

                var folderName = $"{data.LastName}_{data.FirstName}_{DateTime.Now:yyyyMMdd_HHmmss}";
                var safe = string.Concat(folderName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                var folder = Path.Combine(root, safe);
                Directory.CreateDirectory(folder);

                if (!string.IsNullOrEmpty(photoPath) && File.Exists(photoPath))
                {
                    var ext = Path.GetExtension(photoPath);
                    var dest = Path.Combine(folder, $"photo{ext}");
                    SafeFileService.CopyFile(photoPath, dest);
                    data.Files.Photo = $"photo{ext}";
                }

                if (!string.IsNullOrEmpty(passportPath) && File.Exists(passportPath))
                {
                    var ext = Path.GetExtension(passportPath);
                    var dest = Path.Combine(folder, $"passport{ext}");
                    SafeFileService.CopyFile(passportPath, dest);
                    data.Files.Passport = $"passport{ext}";
                }

                if (papers is { Count: > 0 } ? !SaveData(folder, data, papers) : !SaveData(folder, data))
                {
                    DeleteCandidate(folder);
                    return string.Empty;
                }
                return folder;
            }
            catch (Exception ex)
            {
                LoggingService.LogError("CandidateService.SaveNewCandidate", ex);
                return string.Empty;
            }
        }

        public bool DeleteCandidate(string candidateFolder)
        {
            if (string.IsNullOrEmpty(candidateFolder) || !Directory.Exists(candidateFolder))
                return true;

            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        foreach (var file in Directory.GetFiles(candidateFolder, "*", SearchOption.AllDirectories))
                            File.SetAttributes(file, FileAttributes.Normal);
                        Directory.Delete(candidateFolder, true);
                        return true;
                    }
                    catch
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        Thread.Sleep(200);
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("CandidateService.DeleteCandidate", ex);
            }
            return !Directory.Exists(candidateFolder);
        }

        public async Task<bool> DeleteCandidateAsync(string candidateFolder)
        {
            if (string.IsNullOrEmpty(candidateFolder) || !Directory.Exists(candidateFolder))
                return true;

            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        foreach (var file in Directory.GetFiles(candidateFolder, "*", SearchOption.AllDirectories))
                            File.SetAttributes(file, FileAttributes.Normal);
                        Directory.Delete(candidateFolder, true);
                        return true;
                    }
                    catch
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        await Task.Delay(200);
                    }
                }
            }
            catch (Exception ex)
            {
                LoggingService.LogError("CandidateService.DeleteCandidateAsync", ex);
            }
            return !Directory.Exists(candidateFolder);
        }

        private static string ResolvePhoto(string folder, CandidateData data)
        {
            if (!string.IsNullOrEmpty(data.Files.Photo))
            {
                var p = Path.Combine(folder, data.Files.Photo);
                if (File.Exists(p)) return p;
            }

            foreach (var ext in new[] { ".jpg", ".jpeg", ".png" })
            {
                var p = Path.Combine(folder, $"photo{ext}");
                if (File.Exists(p)) return p;
            }
            return string.Empty;
        }
    }
}
