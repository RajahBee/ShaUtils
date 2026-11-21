using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ShaUtils
{
    /// <summary>
    /// A theme-aware replacement for <see cref="MessageBox"/> that inherits ShaUtils theme brushes and title bar styling.
    /// </summary>
    public partial class ThemedMessageBox : Window
    {
        private MessageBoxResult _result = MessageBoxResult.None;

        private ThemedMessageBox(
            string messageBoxText,
            string caption,
            MessageBoxButton button,
            MessageBoxImage icon,
            MessageBoxResult defaultResult)
        {
            InitializeComponent();
            ThemeManager.ApplyWindowTitleBarTheme(this);

            Title = caption;
            MessageTextBlock.Text = messageBoxText;

            ConfigureIcon(icon);
            ConfigureButtons(button, defaultResult);
        }

        /// <summary>
        /// Displays a themed message box without an explicit owner window.
        /// </summary>
        /// <param name="messageBoxText">The message text to display.</param>
        /// <param name="caption">The window title.</param>
        /// <param name="button">The button set to display.</param>
        /// <param name="icon">The status icon to display.</param>
        /// <param name="defaultResult">The default button result when the user presses Enter.</param>
        /// <returns>The <see cref="MessageBoxResult"/> corresponding to the button clicked by the user.</returns>
        public static MessageBoxResult Show(
            string messageBoxText,
            string caption = "",
            MessageBoxButton button = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None,
            MessageBoxResult defaultResult = MessageBoxResult.None)
        {
            Window? activeOwner = Application.Current?.Windows
                .OfType<Window>()
                .FirstOrDefault(w => w.IsActive && w.IsVisible)
                ?? Application.Current?.MainWindow;

            return ShowInternal(activeOwner, messageBoxText, caption, button, icon, defaultResult);
        }

        /// <summary>
        /// Displays a themed message box owned by <paramref name="owner"/>.
        /// </summary>
        /// <param name="owner">The owner window.</param>
        /// <param name="messageBoxText">The message text to display.</param>
        /// <param name="caption">The window title.</param>
        /// <param name="button">The button set to display.</param>
        /// <param name="icon">The status icon to display.</param>
        /// <param name="defaultResult">The default button result when the user presses Enter.</param>
        /// <returns>The <see cref="MessageBoxResult"/> corresponding to the button clicked by the user.</returns>
        public static MessageBoxResult Show(
            Window owner,
            string messageBoxText,
            string caption = "",
            MessageBoxButton button = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None,
            MessageBoxResult defaultResult = MessageBoxResult.None)
        {
            return ShowInternal(owner, messageBoxText, caption, button, icon, defaultResult);
        }

        private static MessageBoxResult ShowInternal(
            Window? owner,
            string messageBoxText,
            string caption,
            MessageBoxButton button,
            MessageBoxImage icon,
            MessageBoxResult defaultResult)
        {
            var dialog = new ThemedMessageBox(messageBoxText, caption, button, icon, defaultResult);
            if (owner != null && owner.IsLoaded && owner.IsVisible)
            {
                dialog.Owner = owner;
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            dialog.ShowDialog();
            return dialog._result;
        }

        private void ConfigureIcon(MessageBoxImage icon)
        {
            // Map standard MessageBoxImage values to theme-aware vector-like text badges.
            string? glyph = null;
            string? brushKey = null;

            switch (icon)
            {
                case MessageBoxImage.Information:
                    glyph = "i";
                    brushKey = "SelectionBackgroundBrush";
                    break;
                case MessageBoxImage.Question:
                    glyph = "?";
                    brushKey = "SelectionBackgroundBrush";
                    break;
                case MessageBoxImage.Warning:
                    glyph = "!";
                    brushKey = "LogWarningBrush";
                    break;
                case MessageBoxImage.Error:
                    glyph = "×";
                    brushKey = "LogErrorBrush";
                    break;
            }

            if (glyph != null && brushKey != null)
            {
                IconBadge.Visibility = Visibility.Visible;
                IconGlyph.Text = glyph;
                IconBadge.SetResourceReference(Border.BorderBrushProperty, brushKey);
                IconBadge.BorderThickness = new Thickness(2);
                IconGlyph.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            }
        }

        private void ConfigureButtons(MessageBoxButton button, MessageBoxResult defaultResult)
        {
            switch (button)
            {
                case MessageBoxButton.OK:
                    AddButton("OK", MessageBoxResult.OK, isDefault: true, isCancel: true);
                    break;
                case MessageBoxButton.OKCancel:
                    AddButton("OK", MessageBoxResult.OK, isDefault: defaultResult != MessageBoxResult.Cancel, isCancel: false);
                    AddButton("Cancel", MessageBoxResult.Cancel, isDefault: defaultResult == MessageBoxResult.Cancel, isCancel: true);
                    break;
                case MessageBoxButton.YesNo:
                    AddButton("Yes", MessageBoxResult.Yes, isDefault: defaultResult != MessageBoxResult.No, isCancel: false);
                    AddButton("No", MessageBoxResult.No, isDefault: defaultResult == MessageBoxResult.No, isCancel: true);
                    break;
                case MessageBoxButton.YesNoCancel:
                    AddButton("Yes", MessageBoxResult.Yes, isDefault: defaultResult is MessageBoxResult.None or MessageBoxResult.Yes, isCancel: false);
                    AddButton("No", MessageBoxResult.No, isDefault: defaultResult == MessageBoxResult.No, isCancel: false);
                    AddButton("Cancel", MessageBoxResult.Cancel, isDefault: defaultResult == MessageBoxResult.Cancel, isCancel: true);
                    break;
            }
        }

        private void AddButton(string label, MessageBoxResult result, bool isDefault, bool isCancel)
        {
            var btn = new Button
            {
                Content = label,
                MinWidth = 82,
                Padding = new Thickness(12, 5, 12, 5),
                Margin = ButtonsPanel.Children.Count > 0 ? new Thickness(8, 0, 0, 0) : new Thickness(0),
                IsDefault = isDefault,
                IsCancel = isCancel
            };

            btn.Click += (_, _) =>
            {
                _result = result;
                DialogResult = result is MessageBoxResult.OK or MessageBoxResult.Yes;
                Close();
            };

            ButtonsPanel.Children.Add(btn);
        }
    }
}
