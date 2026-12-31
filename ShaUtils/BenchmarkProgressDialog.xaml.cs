using System.ComponentModel;
using System.Windows;

namespace ShaUtils;

/// <summary>
/// Modal progress dialog displayed during drive benchmarking to show live phase updates,
/// provide a cancel escape hatch, and close automatically when benchmarking finishes.
/// </summary>
public partial class BenchmarkProgressDialog : Window
{
    private readonly CancellationTokenSource _cancellationTokenSource;
    private readonly Func<IProgress<string>, CancellationToken, Task<DriveBenchmarkResult?>> _benchmarkWork;
    private bool _isFinished;
    private bool _isCanceling;

    /// <summary>
    /// Initializes a new instance of <see cref="BenchmarkProgressDialog"/> and prepares it to run
    /// <paramref name="benchmarkWork"/> once the dialog is rendered on screen.
    /// </summary>
    /// <param name="driveLabel">Display label of the drive being benchmarked (for example, <c>C:</c>).</param>
    /// <param name="mediaDescription">Detected storage description shown alongside <paramref name="driveLabel"/>.</param>
    /// <param name="cancellationTokenSource">Token source canceled if the user clicks Cancel, presses Esc, or closes the window.</param>
    /// <param name="benchmarkWork">Asynchronous benchmark delegate accepting live phase progress and cancellation token.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="cancellationTokenSource"/> or <paramref name="benchmarkWork"/> is <see langword="null"/>.
    /// </exception>
    public BenchmarkProgressDialog(
        string driveLabel,
        string mediaDescription,
        CancellationTokenSource cancellationTokenSource,
        Func<IProgress<string>, CancellationToken, Task<DriveBenchmarkResult?>> benchmarkWork)
    {
        ArgumentNullException.ThrowIfNull(cancellationTokenSource);
        ArgumentNullException.ThrowIfNull(benchmarkWork);

        _cancellationTokenSource = cancellationTokenSource;
        _benchmarkWork = benchmarkWork;

        InitializeComponent();
        ThemeManager.ApplyWindowTitleBarTheme(this);

        HeaderTextBlock.Text = $"Please wait, benchmarking speeds on {driveLabel} ({mediaDescription})...";
        StatusTextBlock.Text = "Sampling readable files...";
    }

    /// <summary>Gets the completed benchmark result, or <see langword="null"/> if skipped, canceled, or failed.</summary>
    public DriveBenchmarkResult? Result { get; private set; }

    /// <summary>Gets a value indicating whether the benchmark ended due to cancellation.</summary>
    public bool WasCanceled { get; private set; }

    /// <summary>Gets the unexpected exception thrown by the benchmark, if any.</summary>
    public Exception? Error { get; private set; }

    /// <summary>
    /// Starts the benchmark after the dialog renders so the user immediately sees live feedback,
    /// then captures the outcome and closes automatically.
    /// </summary>
    private async void Window_ContentRendered(object? sender, EventArgs e)
    {
        IProgress<string> phaseProgress = new Progress<string>(status => StatusTextBlock.Text = status);

        try
        {
            Result = await _benchmarkWork(phaseProgress, _cancellationTokenSource.Token);
        }
        catch (OperationCanceledException)
        {
            WasCanceled = true;
        }
        catch (Exception ex)
        {
            Error = ex;
        }
        finally
        {
            _isFinished = true;
            Close();
        }
    }

    /// <summary>
    /// Defers closing while worker threads unwind so cancellation completes cleanly before returning to the caller.
    /// </summary>
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isFinished)
        {
            e.Cancel = true;
            RequestCancel();
        }
    }

    /// <summary>
    /// Requests cancellation when the user clicks the Cancel button.
    /// </summary>
    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        RequestCancel();
    }

    private void RequestCancel()
    {
        if (_isCanceling || _isFinished)
        {
            return;
        }

        _isCanceling = true;
        StatusTextBlock.Text = "Canceling benchmark...";
        CancelButton.Content = "Canceling...";
        CancelButton.IsEnabled = false;
        _cancellationTokenSource.Cancel();
    }
}
