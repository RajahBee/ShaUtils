using System.Windows;

namespace ShaUtils
{
    /// <summary>
    /// Specifies the comparison strategy used when comparing two folders.
    /// </summary>
    public enum ComparisonType
    {
        NamesSizesAndDates = 0,
        Crc64 = 1,
        Sha256 = 2
    }

    /// <summary>
    /// Specifies how existing and generated .sha256 files are handled during a SHA256 folder comparison.
    /// </summary>
    public enum Sha256Action
    {
        GenerateOverwriteHidden = 0,
        GenerateOverwriteVisible = 1,
        IgnoreExisting = 2,
        DeleteExisting = 3,
        CompareExistingOnly = 4
    }

    /// <summary>
    /// Dialog for reviewing the two selected folders and configuring comparison options.
    /// </summary>
    public partial class CompareFoldersDialog : Window
    {
        /// <summary>Gets the selected folder comparison type.</summary>
        public ComparisonType SelectedComparisonType { get; private set; } = ComparisonType.NamesSizesAndDates;

        /// <summary>Gets the selected .sha256 file handling mode when <see cref="ComparisonType.Sha256"/> is chosen.</summary>
        public Sha256Action SelectedSha256Action { get; private set; } = Sha256Action.GenerateOverwriteHidden;

        /// <summary>
        /// Initializes a new instance of the <see cref="CompareFoldersDialog"/> class.
        /// </summary>
        /// <param name="folderAPath">Path of the first folder to compare.</param>
        /// <param name="folderBPath">Path of the second folder to compare.</param>
        public CompareFoldersDialog(string folderAPath, string folderBPath)
        {
            InitializeComponent();
            ThemeManager.ApplyWindowTitleBarTheme(this);
            FolderAPathTextBlock.Text = folderAPath;
            FolderBPathTextBlock.Text = folderBPath;
        }

        private void ComparisonTypeComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            // Ensure the panel is initialized before accessing it to prevent NullReferenceException
            if (Sha256OptionsPanel == null) return;

            // Index 2 is SHA256 in the ComboBox items
            Sha256OptionsPanel.Visibility = ComparisonTypeComboBox.SelectedIndex == 2
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void CompareButton_Click(object sender, RoutedEventArgs e)
        {
            SelectedComparisonType = (ComparisonType)ComparisonTypeComboBox.SelectedIndex;

            if (SelectedComparisonType == ComparisonType.Sha256)
            {
                if (RbGenerateOverwriteHidden.IsChecked == true)
                {
                    SelectedSha256Action = Sha256Action.GenerateOverwriteHidden;
                }
                else if (RbGenerateOverwriteVisible.IsChecked == true)
                {
                    SelectedSha256Action = Sha256Action.GenerateOverwriteVisible;
                }
                else if (RbIgnoreExisting.IsChecked == true)
                {
                    SelectedSha256Action = Sha256Action.IgnoreExisting;
                }
                else if (RbDeleteExisting.IsChecked == true)
                {
                    // Require explicit confirmation before proceeding with a destructive .sha256 cleanup across both folders.
                    var confirm = ThemedMessageBox.Show(
                        this,
                        "This will permanently delete all existing .sha256 files found in both selected folders before running the comparison.\n\nAre you sure you want to continue?",
                        "Confirm Delete Existing .sha256 Files",
                        MessageBoxButton.OKCancel,
                        MessageBoxImage.Warning,
                        MessageBoxResult.Cancel);

                    if (confirm != MessageBoxResult.OK)
                    {
                        return;
                    }

                    SelectedSha256Action = Sha256Action.DeleteExisting;
                }
                else if (RbCompareExistingOnly.IsChecked == true)
                {
                    SelectedSha256Action = Sha256Action.CompareExistingOnly;
                }
            }

            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
