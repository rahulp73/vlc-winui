using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace VlcWinUI.Models;

[Microsoft.UI.Xaml.Data.Bindable]
public sealed class PlaylistItem : INotifyPropertyChanged
{
    private bool _isPlaying;
    private string _durationText = string.Empty;

    public string Title { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty; // file path or network URI
    public bool IsNetworkUri => Source.Contains("://", System.StringComparison.Ordinal);

    public string DurationText
    {
        get => _durationText;
        set { if (_durationText != value) { _durationText = value; OnPropertyChanged(); } }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying != value)
            {
                _isPlaying = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IndicatorVisibility));
                OnPropertyChanged(nameof(TitleBrush));
            }
        }
    }

    public Visibility IndicatorVisibility => IsPlaying ? Visibility.Visible : Visibility.Collapsed;

    public Brush TitleBrush
    {
        get
        {
            var res = Application.Current.Resources;
            if (IsPlaying && res.TryGetValue("AccentTextFillColorPrimaryBrush", out object? ab) && ab is Brush accentBrush)
                return accentBrush;
            if (res.TryGetValue("TextFillColorPrimaryBrush", out object? pb) && pb is Brush primaryBrush)
                return primaryBrush;
            return new SolidColorBrush(Color.FromArgb(255, 238, 238, 238));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
