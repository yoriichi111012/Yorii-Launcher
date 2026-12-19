using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Yorii_Launcher.Models
{
    public partial class ModItem : INotifyPropertyChanged
    {
        private bool isEnabled;
        private bool hasUpdate;
        private string? latestVersion;

        public string? Name { get; set; }

        public string? Version { get; set; }

        public string? FilePath { get; set; }

        public BitmapImage? Icon { get; set; }

        public string? ModId { get; set; }

        public string? CachedModrinthSlug { get; set; }

        // sha1 of the jar contents, used to identify the mod on modrinth
        // regardless of filename or where the jar was obtained from
        public string? Sha1 { get; set; }

        public string? ProjectId { get; set; }

        public string? VersionId { get; set; }

        public string? LatestVersionId { get; set; }

        public bool HasUpdate
        {
            get => hasUpdate;
            set
            {
                hasUpdate = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UpdateBadge));
                OnPropertyChanged(nameof(UpdateBadgeVisibility));
            }
        }

        public string? LatestVersion
        {
            get => latestVersion;
            set
            {
                latestVersion = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UpdateBadge));
            }
        }

        public string UpdateBadge => HasUpdate ? $"Update available: {LatestVersion}" : "";

        public Visibility UpdateBadgeVisibility => HasUpdate ? Visibility.Visible : Visibility.Collapsed;

        public bool IsEnabled
        {
            get => isEnabled;
            set
            {
                isEnabled = value;
                OnPropertyChanged();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged(
            [CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
        }
    }
}
