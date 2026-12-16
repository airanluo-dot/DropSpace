if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') { throw 'Instrument only the hosted preview.' }
$path='src/DropSpace.App/Services/Diagnostics/MusicVisualSmoke.cs'
$code=[IO.File]::ReadAllText("$PWD/$path")
$code=$code.Replace('window.Content = null;', 'Switch(window, null);').Replace('window.Content = root;', 'Switch(window, root);').Replace('window.Content = selectorRoot;', 'Switch(window, selectorRoot);').Replace('window.Content = expandedRoot;', 'Switch(window, expandedRoot);')
$instrument=@'
    private static void Switch(Window window, Grid? next) {
        if(Environment.GetEnvironmentVariable("DROPSPACE_LAYOUT_TEST")=="persistent"){
            if (window.Content is not Border) window.Content = new Border();
            ((Border)window.Content).Child = next;
        }else window.Content=next;
    }
    private static async Task WaitForLayoutAsync(FrameworkElement root)
'@
$code=$code.Replace('    private static async Task WaitForLayoutAsync(FrameworkElement root)',$instrument)
$instrument=@'
        var count = 0;
        int loaded = 0, rooted = 0, nonzero = 0, resized = 0;
        double worst=0, previousMs=0;
        void Evidence(bool passed) {
            var file=Environment.GetEnvironmentVariable("DROPSPACE_LAYOUT_REPORT");
            if (file!=null) File.AppendAllText(file,JsonSerializer.Serialize(new { passed, count, loaded, rooted, nonzero, resized, elapsed=deadline.Elapsed.TotalMilliseconds,worst, x=root.ActualWidth, y=root.ActualHeight, root.IsLoaded })+"\n");
        }
        while (deadline.Elapsed < TimeSpan.FromSeconds(10))
'@
$code=$code.Replace('        while (deadline.Elapsed < TimeSpan.FromSeconds(10))',$instrument)
$instrument=@'
            count++;
            var ms=deadline.Elapsed.TotalMilliseconds;
            worst=Math.Max(worst,ms-previousMs);
            previousMs=ms;
            if(root.IsLoaded)loaded++;
            if(root.XamlRoot!=null)rooted++;
            if(size.Width>0&&size.Height>0)nonzero++;
            if(size!=previous)resized++;
            if (root.IsLoaded && root.XamlRoot is not null && size.Width > 0 && size.Height > 0 && size == previous)
'@
$code=$code.Replace('            if (root.IsLoaded && root.XamlRoot is not null && size.Width > 0 && size.Height > 0 && size == previous)',$instrument)
$code=$code.Replace('if (++stable >= 3) return;', 'if (++stable >= 3) { Evidence(true); return; }')
$code=$code.Replace('throw new TimeoutException("The native WinUI visual tree', 'Evidence(false); throw new TimeoutException("The native WinUI visual tree')
[IO.File]::WriteAllText("$PWD/$path",$code)
