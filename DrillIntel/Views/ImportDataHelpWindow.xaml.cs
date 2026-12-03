using System.Windows;

namespace DrillIntel.Views
{
    public partial class ImportDataHelpWindow : Window
    {
        public ImportDataHelpWindow()
        {
            InitializeComponent();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}

