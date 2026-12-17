using System.Diagnostics;

namespace HomeOps.Api.Displays;

internal static class WindowsLockScreen
{
    // Use inbox Windows PowerShell's WinRT projection without making HomeOps Windows-only.
    private const string Script = """
        $ErrorActionPreference = 'Stop'
        $path = $env:HOMEOPS_LOCK_IMAGE
        Add-Type -AssemblyName System.Drawing
        $image = [Drawing.Image]::FromFile($path)
        try {
            if ($image.RawFormat.Guid -ne [Drawing.Imaging.ImageFormat]::Png.Guid) { throw 'Expected PNG' }
        } finally { $image.Dispose() }

        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $lock = [Windows.System.UserProfile.LockScreen,Windows.System.UserProfile,ContentType=WindowsRuntime]
        $storage = [Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
        function Get-AsTask($typeName) {
            [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
                $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
                    $_.GetParameters()[0].ParameterType.Name -eq $typeName
            }
        }
        $open = (Get-AsTask 'IAsyncOperation`1').MakeGenericMethod($storage)
        $file = $open.Invoke($null, @($storage::GetFileFromPathAsync($path))).GetAwaiter().GetResult()
        $wait = Get-AsTask 'IAsyncAction'
        $action = $lock::SetImageFileAsync($file)
        $wait.Invoke($null, @($action)).GetAwaiter().GetResult() | Out-Null
        if ($lock::OriginalImageFile.LocalPath -ne $path) { throw 'Lock screen readback failed' }
        """;

    public static async Task ApplyAsync(string path, CancellationToken token)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || !Environment.UserInteractive ||
            Process.GetCurrentProcess().SessionId == 0 || (Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess))
            throw new InvalidOperationException("Run HomeOps in the signed-in Windows user's native desktop session.");

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", Script }
        };
        start.Environment["HOMEOPS_LOCK_IMAGE"] = path;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("PowerShell unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(await errors))
                throw new InvalidOperationException("Windows could not validate or set the lock image. Check personalization policy and session.");
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw new TimeoutException("Windows lock screen operation timed out.");
        }
    }
}
