using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OpenUtau.App.Views {
    public partial class ImportProjectDialog : Window {
        public enum Result {
            Cancelled,
            AsNewProject,
            AsTracks,
        }

        public ImportProjectDialog(string[] files) {
            InitializeComponent();
            FilesList.ItemsSource = files;
        }

        private void ImportAsTracks(object? sender, RoutedEventArgs e) {
            Close(Result.AsTracks);
        }

        private void ImportAsNewProject(object? sender, RoutedEventArgs e) {
            Close(Result.AsNewProject);
        }
    }
}
