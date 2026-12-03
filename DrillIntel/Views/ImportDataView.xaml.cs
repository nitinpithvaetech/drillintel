using System;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DrillIntel.Models;
using DrillIntel.ViewModels;

namespace DrillIntel.Views
{
    public partial class ImportDataView : UserControl
    {
        public ImportDataView()
        {
            InitializeComponent();
        }

        private ImportDataViewModel? ViewModel => DataContext as ImportDataViewModel;

        private void DropZone_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (files.Length > 0 && ViewModel != null)
                {
                    ViewModel.DropFileCommand.Execute(files[0]);
                }
            }
        }

        private void DropZone_Click(object sender, MouseButtonEventArgs e)
        {
            ViewModel?.UploadFileCommand.Execute(null);
        }

        private void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Do nothing, required for routing if we kept the handler in XAML, 
            // but we can just leave it empty or remove it from XAML.
        }

        private void ImportSettingsPanel_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (Keyboard.FocusedElement is TextBox textBox)
                {
                    var binding = textBox.GetBindingExpression(TextBox.TextProperty);
                    binding?.UpdateSource();
                }

                if (ViewModel?.ApplySettingsCommand.CanExecute(null) == true)
                {
                    ViewModel.ApplySettingsCommand.Execute(null);
                }
                e.Handled = true;
            }
        }

        private void ApplySettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (Keyboard.FocusedElement is TextBox textBox)
            {
                var binding = textBox.GetBindingExpression(TextBox.TextProperty);
                binding?.UpdateSource();
            }
        }

        private void ChannelMappingDataGrid_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete && Keyboard.FocusedElement is not TextBox)
            {
                e.Handled = true;
            }
        }

        private void HelpButton_Click(object sender, RoutedEventArgs e)
        {
            var helpWindow = new ImportDataHelpWindow
            {
                Owner = Window.GetWindow(this) ?? Application.Current?.MainWindow
            };
            helpWindow.ShowDialog();
        }
    }
}
