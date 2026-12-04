using Avalonia.Controls;
using Avalonia.Interactivity;
using Conch.Services.Roles;
using Conch.ViewModel;
using Iciclecreek.Avalonia.WindowManager;

namespace Conch.Views
{
    /// <summary>
    /// Preferences: which app serves each role, the shell's hotkeys, how Conch looks, and
    /// what it is running on.
    /// </summary>
    public partial class SettingsDialog : ManagedWindow
    {
        /// <summary>The tab About Conch opens to.</summary>
        public const string AboutTab = "About";

        /// <param name="tab">The header of the tab to open on; the first when null.</param>
        /// <param name="detection">
        /// The search for the apps behind roles and file types, when it is still running; the
        /// lists are rebuilt when it finishes.
        /// </param>
        public SettingsDialog(AppViewModel appViewModel, RoleRegistry roles, string? tab = null, Task? detection = null)
        {
            InitializeComponent();

            // Choices are written as they are made, so there is no Save button and nothing to
            // lose by closing the window.
            var viewModel = new SettingsViewModel(appViewModel, roles);
            DataContext = viewModel;

            // A binding half-recorded when the window goes would otherwise keep every key press.
            Closed += (_, _) => viewModel.StopRecording();

            if (detection is { IsCompleted: false })
            {
                RefreshWhenDetected(viewModel, detection);
            }

            if (tab != null)
            {
                Tabs.SelectedItem = Tabs.Items.OfType<TabItem>()
                    .FirstOrDefault(t => string.Equals(t.Header as string, tab, StringComparison.Ordinal));
            }
        }

        private async void RefreshWhenDetected(SettingsViewModel viewModel, Task detection)
        {
            var closed = false;
            Closed += (_, _) => closed = true;

            viewModel.IsDetectingApps = true;
            try
            {
                await detection;
            }
            catch
            {
                // Detection logs its own failures; the lists show what is known.
            }

            viewModel.IsDetectingApps = false;
            if (!closed)
            {
                viewModel.RefreshApps();
            }
        }

        private void OnClose(object? sender, RoutedEventArgs e) => Close();
    }
}
