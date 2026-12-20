using System.Windows;
using System.Windows.Controls;
using Jolti.Core;
using Jolti.ViewModels;
namespace Jolti.Views;

/// <summary>File and confirmation dialogs are view-only behavior; everything else is in the view model.</summary>
public partial class VoiceStudioView : System.Windows.Controls.UserControl
{
    public VoiceStudioView() => InitializeComponent();
    private VoiceStudioViewModel? Model => DataContext as VoiceStudioViewModel;

    private async void ImportRecording(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Choose a voice recording", Filter = "Audio files|*.wav;*.mp3;*.m4a;*.aac;*.wma;*.flac;*.aiff;*.mp4|All files|*.*", CheckFileExists = true };
        if (Model != null && dialog.ShowDialog(Window.GetWindow(this)) == true) await Model.ImportSampleAsync(dialog.FileName);
    }
    private void DeleteProfile(object sender, RoutedEventArgs e)
    {
        if (Model?.SelectedProfile is not { } profile) return;
        var answer = System.Windows.MessageBox.Show(Window.GetWindow(this)!, $"Delete the voice “{profile.Name}” and its recording? This cannot be undone.", "Jolti", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) Model.DeleteProfileCommand.Execute(null);
    }
    private async void ExportWav(object sender, RoutedEventArgs e) => await ExportAsync(sender, "wav", "WAV audio|*.wav");
    private async void ExportMp3(object sender, RoutedEventArgs e) => await ExportAsync(sender, "mp3", "MP3 audio|*.mp3");
    private async Task ExportAsync(object sender, string extension, string filter)
    {
        // History buttons carry their own entry; the player's buttons export the current one.
        var generation = (sender as FrameworkElement)?.Tag as VoiceGeneration ?? Model?.CurrentGeneration;
        if (Model == null || generation == null) return;
        var name = string.Concat(generation.VoiceName.Split(Path.GetInvalidFileNameChars()));
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "Export speech", FileName = $"{name} {generation.Date.LocalDateTime:yyyy-MM-dd HHmm}.{extension}", DefaultExt = extension, AddExtension = true, Filter = filter };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await Model.ExportAsync(generation, dialog.FileName);
    }
}
