using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.ViewModels
{
    /// <summary>
    /// The «Agency stamp» block in the firm window: the stamp of the agency typed on the Agency tab
    /// (found by its IČO or name), shared by every firm of that agency.
    /// </summary>
    public sealed class AgencyStampViewModel : ViewModelBase
    {
        private const int MaxOriginalSide = 1200;

        private readonly AgencyStampService _service;
        private readonly Func<string?> _agencyKey;
        private string? _key;
        private readonly DispatcherTimer _strengthTimer;
        private BitmapSource? _preview;
        private double _strength = AgencyStampService.DefaultStrength;
        private bool _isBusy;
        private int _version;

        public AgencyStampViewModel(AgencyStampService service, Func<string?> agencyKey)
        {
            _service = service;
            _agencyKey = agencyKey;
            _strengthTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _strengthTimer.Tick += async (_, _) =>
            {
                _strengthTimer.Stop();
                await RedoFromOriginalAsync();
            };
            UploadCommand = new AsyncRelayCommand(_ => UploadAsync(), _ => HasAgency && !IsBusy);
            DeleteCommand = new RelayCommand(_ => Delete(), _ => HasImage && !IsBusy);
            Reload();
        }

        private static string Res(string key) => Application.Current?.TryFindResource(key) as string ?? key;

        /// <summary>False until the agency has a name or an IČO: there is nothing to file the stamp under.</summary>
        public bool HasAgency => !string.IsNullOrEmpty(_key);

        public BitmapSource? Preview
        {
            get => _preview;
            private set
            {
                if (SetProperty(ref _preview, value))
                    OnPropertyChanged(nameof(HasImage));
            }
        }

        public bool HasImage => _preview != null;

        public bool IsBusy
        {
            get => _isBusy;
            private set => SetProperty(ref _isBusy, value);
        }

        /// <summary>0…1: how much light grey is still taken as paper.</summary>
        public double Strength
        {
            get => _strength;
            set
            {
                if (!SetProperty(ref _strength, Math.Clamp(value, 0, 1)) || !HasImage)
                    return;
                _strengthTimer.Stop();
                _strengthTimer.Start();
            }
        }

        public ICommand UploadCommand { get; }
        public ICommand DeleteCommand { get; }

        /// <summary>Called when the agency's name or IČO changes: shows that agency's stamp.</summary>
        public void Reload()
        {
            var key = _agencyKey();
            if (key != _key)
            {
                _key = key;
                _version++;
                _strengthTimer.Stop();
                _strength = AgencyStampService.DefaultStrength;
                OnPropertyChanged(nameof(Strength));
                OnPropertyChanged(nameof(HasAgency));
            }
            Preview = ToBitmap(_service.Load(_key));
        }

        private async Task UploadAsync()
        {
            var dialog = new OpenFileDialog
            {
                Filter = Res("StampFileFilter") + "|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif",
                Title = Res("StampKindStamp")
            };
            if (dialog.ShowDialog() != true)
                return;

            var key = _key;
            if (string.IsNullOrEmpty(key))
                return;
            IsBusy = true;
            try
            {
                var file = dialog.FileName;
                var strength = Strength = AgencyStampService.DefaultStrength;
                _strengthTimer.Stop();
                var result = await Task.Run(() =>
                {
                    var original = Normalize(File.ReadAllBytes(file));
                    return (original, cleaned: AgencyStampService.RemoveBackground(original, strength));
                });
                if (result.cleaned == null)
                {
                    ToastService.Instance.Warning(Res("StampNothingFound"));
                    return;
                }
                _service.Save(key, result.cleaned, result.original);
                _version++;
                if (key != _key)
                    return;
                Preview = ToBitmap(result.cleaned);
                ToastService.Instance.Success(Res("StampSaved"));
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AgencyImageSlotViewModel.Upload", ex.Message);
                ToastService.Instance.Warning(Res("StampLoadError"));
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>The slider moved: the photo is cleaned again with the new strength.</summary>
        private async Task RedoFromOriginalAsync()
        {
            var key = _key;
            var original = _service.LoadOriginal(key);
            if (original == null || string.IsNullOrEmpty(key))
                return;
            var strength = Strength;
            var version = ++_version;
            IsBusy = true;
            try
            {
                var cleaned = await Task.Run(() => AgencyStampService.RemoveBackground(original, strength));
                if (version != _version)
                    return;
                if (cleaned == null)
                {
                    ToastService.Instance.Warning(Res("StampNothingFound"));
                    return;
                }
                _service.Save(key, cleaned, null);
                Preview = ToBitmap(cleaned);
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AgencyImageSlotViewModel.Redo", ex.Message);
                ToastService.Instance.Warning(Res("StampLoadError"));
            }
            finally
            {
                if (version == _version)
                    IsBusy = false;
            }
        }

        private void Delete()
        {
            try
            {
                _strengthTimer.Stop();
                _version++;
                _service.Delete(_key);
                Preview = null;
                Strength = AgencyStampService.DefaultStrength;
            }
            catch (Exception ex)
            {
                LoggingService.LogWarning("AgencyImageSlotViewModel.Delete", ex.Message);
                ToastService.Instance.Warning(Res("StampLoadError"));
            }
        }

        /// <summary>Any picture becomes a PNG no larger than 1200 px, so the kept photo stays small.</summary>
        private static byte[] Normalize(byte[] bytes)
        {
            using var input = new MemoryStream(bytes);
            BitmapSource frame = BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var longest = Math.Max(frame.PixelWidth, frame.PixelHeight);
            if (longest > MaxOriginalSide)
            {
                var scale = (double)MaxOriginalSide / longest;
                frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }

        private static BitmapSource? ToBitmap(byte[]? png)
        {
            if (png == null || png.Length == 0)
                return null;
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(png);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
