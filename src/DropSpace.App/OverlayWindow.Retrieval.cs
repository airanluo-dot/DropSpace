using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace DropSpace.App;

public sealed partial class OverlayWindow
{
    private bool _retrievalVisible, _retrievalClosing;
    private double _searchDepth = double.NaN;
    private nint _retrievalReturnWindow;
    private uint _retrievalReturnProcess;

    internal static nint CaptureRetrievalForeground() => RetrievalGetForegroundWindow();

    private void OpenRetrieval(nint returnWindow)
    {
        RememberRetrievalForeground(returnWindow);
        _retrievalClosing = false;
        _retrievalVisible = true;
        RetrievalView.ResetPreview();
    }

    private void RememberRetrievalForeground(nint returnWindow)
    {
        if (returnWindow != 0 && returnWindow != _windowHandle)
        {
            _retrievalReturnWindow = returnWindow;
            _ = RetrievalGetWindowThreadProcessId(returnWindow, out _retrievalReturnProcess);
        }
    }

    private void CloseRetrieval(bool animate = false)
    {
        if (!_retrievalVisible && !_pageTransition.SearchMoving) return;
        CancelQuickPanelFocus();
        _retrievalClosing = _retrievalVisible = false;
        RetrievalView.SetActive(false);
        RetrievalView.ResetPreview();
        _pageTransition.SelectSearch(false, !animate || IsReducedMotion());
        UpdateExpandedContentLayout();
    }

    private void UpdateExpandedContentLayout()
    {
        ExpandedContentRoot.Width = ExpandedNaturalWidth;
        ExpandedContentRoot.Height = ExpandedNaturalHeight;
        HistoryView.Visibility = _historyVisible ? Visibility.Visible : Visibility.Collapsed;
        // Only the incoming layer receives input, even while the previous
        // image is still on screen. No timer or delayed navigation callback.
        ExpandedPages.IsHitTestVisible = !_historyVisible && !_retrievalVisible;
        RetrievalView.IsHitTestVisible = _retrievalVisible && !_retrievalClosing;
        ApplySearchDepth();
    }

    private void ApplySearchDepth()
    {
        var p = _pageTransition.SearchProgress;
        var pages = !_historyVisible && (!_retrievalVisible || p < 1);
        var search = !_historyVisible && (_retrievalVisible || p > 0);
        if ((ExpandedPages.Visibility == Visibility.Visible) != pages)
            ExpandedPages.Visibility = pages ? Visibility.Visible : Visibility.Collapsed;
        if ((RetrievalView.Visibility == Visibility.Visible) != search)
            RetrievalView.Visibility = search ? Visibility.Visible : Visibility.Collapsed;
        if (p == _searchDepth) return;
        _searchDepth = p;

        // Search unfolds about the magnifier in the upper-right toolbar.
        // The two layout rectangles stay fixed; only their ink changes.
        // Fade the outgoing text early. At crossover neither set of
        // labels can obscure the other at more than 1/6 opacity.
        static double Ink(double depth) => depth * depth * (1 + 2 * depth) / 3;
        var rest = 1 - p;
        ExpandedPages.Opacity = Ink(rest);
        PagesDepth.ScaleX = PagesDepth.ScaleY = 1 - .018 * p;
        RetrievalView.Opacity = Ink(p);
        SearchDepth.ScaleX = SearchDepth.ScaleY = 1 - .05 * rest;
    }

    private void OnRetrievalPreviewChanged(object? sender, EventArgs args)
    {
        if (_closing || !_retrievalVisible || _presentationSnapshot is null) return;
        ApplySnapshot(_presentationSnapshot, _isActiveWindow, _isActiveWindow,
            _viewModel.FileDragWakeMode, _viewModel.GetOverlayPlacement(_monitor));
    }

    private void OnRetrievalOpen(object sender, RoutedEventArgs args)
    {
        if (_closing || _presentationSnapshot is not { } snapshot) return;
        OpenRetrieval(CaptureRetrievalForeground());
        ApplySnapshot(snapshot, _isActiveWindow, _isActiveWindow, _viewModel.FileDragWakeMode, _viewModel.GetOverlayPlacement(_monitor));
        TryActivateQuickPanel();
    }

    private void OnRetrievalBack(object? sender, EventArgs args)
    {
        if (!_retrievalVisible || _retrievalClosing || _presentationSnapshot is not { } snapshot) return;
        CloseRetrieval(animate: true);
        ApplySnapshot(snapshot, _isActiveWindow, _isActiveWindow, _viewModel.FileDragWakeMode, _viewModel.GetOverlayPlacement(_monitor));
        RetrievalOpenButton.Focus(FocusState.Keyboard);
    }

    private void OnRetrievalTaken(object? sender, EventArgs args)
    {
        // Do not restore foreground after an asynchronous copy if the user has
        // already switched to a different app while it was being prepared.
        var ownsForeground = RetrievalGetForegroundWindow() == _windowHandle;
        _experience.Collapse(); _viewModel.Collapse();
        if (ownsForeground && _retrievalReturnWindow != 0 && RetrievalIsWindow(_retrievalReturnWindow))
        {
            _ = RetrievalGetWindowThreadProcessId(_retrievalReturnWindow, out var process);
            if (process == _retrievalReturnProcess) _ = RetrievalSetForegroundWindow(_retrievalReturnWindow);
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern nint RetrievalGetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RetrievalSetForegroundWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "IsWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RetrievalIsWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint RetrievalGetWindowThreadProcessId(nint window, out uint processId);
}
