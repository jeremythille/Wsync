using System.Diagnostics;
using System.IO;
using System.Text;
using Wsync.Models;

namespace Wsync.Services;

/// <summary>
/// Service for generating and executing WinSCP synchronization scripts
/// </summary>
public class WinScpService
{
    private readonly FtpConnectionConfig _ftpConfig;
    private readonly string _localPath;
    private readonly string _remotePath;
    private readonly List<string> _excludedExtensions;
    private readonly List<string> _excludedFilesFromSync;
    private readonly List<string> _excludedFoldersFromSync;
    private readonly string? _winscpPath;
    private Action<string>? _statusCallback;
    private Process? _currentProcess;  // Track running process for cancellation

    public WinScpService(
        FtpConnectionConfig ftpConfig,
        string localPath,
        string remotePath,
        List<string>? excludedFoldersFromSync = null,
        string? winscpPath = null,
        List<string>? excludedExtensionsFromSync = null,
        List<string>? excludedFilesFromSync = null)
    {
        _ftpConfig = ftpConfig;
        // Normalize local paths using Windows convention (backslashes)
        // Normalize remote paths using Unix convention (forward slashes)
        _localPath = Path.GetFullPath(localPath);  // Windows format with backslashes
        _remotePath = remotePath.Replace("\\", "/");  // Unix format with forward slashes
        
        _excludedExtensions = new List<string>(SyncConstants.DefaultExcludedExtensionsFromSync);
        if (excludedExtensionsFromSync != null)
        {
            _excludedExtensions.AddRange(excludedExtensionsFromSync);
        }
        Log($"Excluded extensions from sync ({_excludedExtensions.Count}): [{string.Join(", ", _excludedExtensions)}]");

        _excludedFilesFromSync = new List<string>(SyncConstants.DefaultExcludedFilesFromSync);
        if (excludedFilesFromSync != null)
        {
            _excludedFilesFromSync.AddRange(excludedFilesFromSync);
        }
        
        // Combine default excluded folders (from sync) with config-provided folders
        _excludedFoldersFromSync = new List<string>(SyncConstants.DefaultExcludedFoldersFromSync);
        if (excludedFoldersFromSync != null)
        {
            _excludedFoldersFromSync.AddRange(excludedFoldersFromSync);
        }
        
        _winscpPath = winscpPath;
    }

    public void SetStatusCallback(Action<string> callback)
    {
        _statusCallback = callback;
    }

    /// <summary>
    /// Gets the WinSCP version string (e.g., "6.5.5")
    /// </summary>
    public string? GetWinScpVersion()
    {
        try
        {
            var winScpPath = FindWinScpExecutable();
            if (string.IsNullOrEmpty(winScpPath))
                return null;

            // Use winscp.exe (GUI) for version info if winscp.com is found in same folder
            // FileVersionInfo works on both .exe and .com
            var versionInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(winScpPath);
            var version = versionInfo.ProductVersion;
            if (!string.IsNullOrEmpty(version))
            {
                // ProductVersion may include extra info like "6.5.5.0", trim to "6.5.5"
                var match = System.Text.RegularExpressions.Regex.Match(version, @"^(\d+\.\d+\.\d+)");
                if (match.Success)
                {
                    var trimmed = match.Groups[1].Value;
                    Log($"Detected WinSCP version: {trimmed}");
                    return trimmed;
                }
                Log($"Detected WinSCP version (raw): {version}");
                return version;
            }
        }
        catch (Exception ex)
        {
            Log($"Could not determine WinSCP version: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Checks if WinSCP version is at least 6.5.5 (required for checksum-based sync)
    /// </summary>
    public bool IsWinScpVersionValid()
    {
        var version = GetWinScpVersion();
        if (string.IsNullOrEmpty(version))
            return false;

        var parts = version.Split('.');
        if (parts.Length < 2)
            return false;

        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
            return false;

        // Need at least 6.5.5
        if (major > 6)
            return true;
        if (major < 6)
            return false;
        
        // major == 6
        if (minor > 5)
            return true;
        if (minor < 5)
            return false;

        // major == 6 and minor == 5, check patch version
        if (parts.Length >= 3 && int.TryParse(parts[2], out var patch))
        {
            return patch >= 5;
        }

        return false;
    }

    /// <summary>
    /// Syncs files from local to FTP (upload) using WinSCP
    /// </summary>
    public async Task SyncToFtpAsync(Action<string>? progressCallback = null)
    {
        // Before sync, remove ReadOnly attributes from all .git/objects files
        // This allows Git to repack them and WinSCP to delete them during sync
        await RemoveReadOnlyAttributesAsync(progressCallback);
        await RunGitGcAsync(progressCallback);
        
        var script = GenerateScript(isUpload: true);
        await ExecuteScriptAsync(script, progressCallback);
    }

    private async Task RunGitGcAsync(Action<string>? progressCallback)
    {
        const string command = "git gc --aggressive --prune=now";
        progressCallback?.Invoke($"Running {command}...");
        Log($"Running '{command}' in {_localPath}");

        var processInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = _localPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        processInfo.ArgumentList.Add("gc");
        processInfo.ArgumentList.Add("--aggressive");
        processInfo.ArgumentList.Add("--prune=now");

        using var process = Process.Start(processInfo)
            ?? throw new InvalidOperationException("Failed to start Git for pre-sync garbage collection.");
        _currentProcess = process;

        try
        {
            var standardOutputTask = process.StandardOutput.ReadToEndAsync();
            var standardErrorTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            var standardOutput = await standardOutputTask;
            var standardError = await standardErrorTask;
            if (!string.IsNullOrWhiteSpace(standardOutput))
            {
                Log($"git gc output: {standardOutput.Trim()}");
            }

            if (!string.IsNullOrWhiteSpace(standardError))
            {
                Log($"git gc diagnostic output: {standardError.Trim()}");
            }

            if (process.ExitCode != 0)
            {
                var details = standardError.Trim();
                if (!string.IsNullOrWhiteSpace(standardOutput))
                {
                    details = string.IsNullOrWhiteSpace(details)
                        ? standardOutput.Trim()
                        : $"{details}{Environment.NewLine}{standardOutput.Trim()}";
                }

                var message = $"'{command}' failed with exit code {process.ExitCode}.";
                if (!string.IsNullOrWhiteSpace(details))
                {
                    message += $" {details}";
                }

                Log(message);
                throw new InvalidOperationException(message);
            }
        }
        finally
        {
            _currentProcess = null;
        }

        Log("Git garbage collection completed successfully.");
        progressCallback?.Invoke("Git garbage collection completed.");
    }

    /// <summary>
    /// Syncs files from FTP to local (download) using WinSCP
    /// </summary>
    public async Task SyncToLocalAsync(Action<string>? progressCallback = null)
    {
        // Before sync, remove ReadOnly attributes from all .git/objects files
        // This allows WinSCP to delete them if needed during sync
        await RemoveReadOnlyAttributesAsync(progressCallback);
        
        var script = GenerateScript(isUpload: false);
        await ExecuteScriptAsync(script, progressCallback);
    }

    /// <summary>
    /// Generates WinSCP script for synchronization
    /// </summary>
    private string GenerateScript(bool isUpload)
    {
        var sb = new StringBuilder();

        // Connection string (with -hostkey=* since /ini=nul means no stored host keys)
        var connectionString = GenerateConnectionString();
        sb.AppendLine($"open {connectionString} -hostkey=*");
        sb.AppendLine();
        
        // Set options to continue on errors instead of aborting
        sb.AppendLine("option batch continue");
        sb.AppendLine("option confirm off");
        sb.AppendLine("option echo off");
        // Force binary transfer to ensure byte-accurate comparison and transfer
        sb.AppendLine("option transfer binary");
        sb.AppendLine();

        // Generate filemask for exclusions
        var filemask = GenerateFilemask();
        
        // Use paths as-is: local paths with Windows backslashes, remote paths with Unix forward slashes
        // WinSCP will handle the path separators correctly for each side
        if (isUpload)
        {
            // Sync local to remote: synchronize remote <local_path> <remote_path>
            // -delete: removes files on remote that don't exist locally
            // -mirror: also transfer local files whose timestamp is OLDER than the remote's
            //          (without it, WinSCP only uploads newer files, so past uploads that
            //          stamped newer remote timestamps would block those files forever)
            // Compare timestamps and checksums, and preserve the source timestamp on transferred files.
            sb.AppendLine($"synchronize remote -delete -mirror -criteria=time,checksum -preservetime -filemask=\"{filemask}\" \"{_localPath}\" \"{_remotePath}\"");
        }
        else
        {
            // Sync remote to local: synchronize local <local_path> <remote_path>
            // -delete: removes files locally that don't exist on remote
            // -mirror: also transfer remote files whose timestamp is OLDER than the local's
            // Compare timestamps and checksums, and preserve the source timestamp on transferred files.
            sb.AppendLine($"synchronize local -delete -mirror -criteria=time,checksum -preservetime -filemask=\"{filemask}\" \"{_localPath}\" \"{_remotePath}\"");
        }

        sb.AppendLine();
        sb.AppendLine("exit");

        return sb.ToString();
    }

    /// <summary>
    /// Generates connection string for WinSCP
    /// Format: ftp://username:password@host:port/
    /// </summary>
    private string GenerateConnectionString()
    {
        var protocol = _ftpConfig.Secure ? "sftp" : "ftp";
        var port = _ftpConfig.Port;
        
        // Escape special characters in password
        var escapedPassword = _ftpConfig.Password.Replace("@", "%40").Replace("\\", "%5C");
        
        return $"{protocol}://{_ftpConfig.Username}:{escapedPassword}@{_ftpConfig.Host}:{port}/";
    }

    /// <summary>
    /// Generates WinSCP filemask for exclusions
    /// Format: |excluded1/;excluded2/;*.ext
    /// Trailing slash on directories makes them recursive automatically
    /// </summary>
    private string GenerateFilemask()
    {
        var exclusions = new List<string>();

        // Add excluded folders with trailing slash for recursive matching
        foreach (var folder in _excludedFoldersFromSync)
        {
            // Trailing / makes WinSCP match this directory recursively
            // and exclude everything inside it
            exclusions.Add($"{folder}/");
        }

        // Add excluded filenames, matching the name at any directory depth
        foreach (var fileName in _excludedFilesFromSync
            .Where(fileName => !string.IsNullOrWhiteSpace(fileName))
            .Select(fileName => fileName.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            exclusions.Add(fileName);
        }

        // Add excluded extensions
        foreach (var ext in _excludedExtensions
            .Where(ext => !string.IsNullOrWhiteSpace(ext))
            .Select(ext => ext.Trim().TrimStart('.'))
            .Where(ext => ext.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            exclusions.Add($"*.{ext}");
        }

        // WinSCP filemask format: |exclude1/;exclude2/;*.ext
        if (exclusions.Count == 0)
            return "";

        var filemask = "|" + string.Join(";", exclusions);
        Log($"Generated filemask with {exclusions.Count} patterns: {filemask}");
        return filemask;
    }

    /// <summary>
    /// Executes WinSCP script and captures output
    /// </summary>
    private async Task ExecuteScriptAsync(string script, Action<string>? progressCallback = null)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"wsync_{Guid.NewGuid()}.txt");
        
        try
        {
            // Write script to temp file
            Log($"Writing WinSCP script to {scriptPath}");
            await File.WriteAllTextAsync(scriptPath, script);
            Log($"Script content:\n{script}");

            // Execute WinSCP
            Log("Executing WinSCP...");
            await ExecuteWinScpAsync(scriptPath, progressCallback);

            Log("Sync completed successfully!");
            
            // Read and log the WinSCP session log for debugging
            try
            {
                var sessionLogPath2 = Directory.GetFiles(Path.GetTempPath(), "wsync_session_*.log")
                    .OrderByDescending(f => File.GetLastWriteTime(f))
                    .FirstOrDefault();
                if (sessionLogPath2 != null && File.Exists(sessionLogPath2))
                {
                    var sessionLog = File.ReadAllText(sessionLogPath2);
                    // Log last 100 lines of session log for debugging
                    var lines = sessionLog.Split('\n');
                    var startIdx = Math.Max(0, lines.Length - 100);
                    Log($"=== WinSCP Session Log (last {lines.Length - startIdx} of {lines.Length} lines) ===");
                    for (int i = startIdx; i < lines.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(lines[i]))
                            Log($"  {lines[i].TrimEnd()}");
                    }
                    Log("=== End WinSCP Session Log ===");
                    // Clean up session log
                    File.Delete(sessionLogPath2);
                }
            }
            catch { /* Ignore logging errors */ }
            
            progressCallback?.Invoke("✓ Sync completed successfully!");
        }
        catch (Exception ex)
        {
            Log($"Error during sync: {ex.Message}");
            progressCallback?.Invoke($"❌ Sync failed: {ex.Message}");
            throw;
        }
        finally
        {
            // Clean up script file
            try
            {
                if (File.Exists(scriptPath))
                {
                    File.Delete(scriptPath);
                    Log($"Cleaned up script file");
                }
            }
            catch (Exception ex)
            {
                Log($"Warning: Could not delete script file: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Runs WinSCP.com with the script and captures output
    /// </summary>
    private async Task ExecuteWinScpAsync(string scriptPath, Action<string>? progressCallback = null)
    {
        // Find WinSCP executable
        var winScpPath = FindWinScpExecutable();
        if (string.IsNullOrEmpty(winScpPath))
        {
            throw new Exception(
                "WinSCP not found. Please install WinSCP or ensure it's in your PATH.\n\n" +
                "Download from: https://winscp.net/download/");
        }

        Log($"Using WinSCP: {winScpPath}");

        // Create a WinSCP session log for debugging
        var sessionLogPath = Path.Combine(Path.GetTempPath(), $"wsync_session_{Guid.NewGuid()}.log");
        Log($"WinSCP session log: {sessionLogPath}");

        var processInfo = new ProcessStartInfo
        {
            FileName = winScpPath,
            // /ini=nul prevents WinSCP from reading local configuration (registry/INI)
            // that may override script settings like synchronization criteria
            // /log= generates WinSCP's internal session log for debugging
            Arguments = $"/ini=nul /log=\"{sessionLogPath}\" /loglevel=1 /script=\"{scriptPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using (var process = Process.Start(processInfo))
        {
            if (process == null)
                throw new Exception("Failed to start WinSCP process");

            // Track process for potential cancellation
            _currentProcess = process;

            try
            {
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                var tcs = new TaskCompletionSource<bool>();

                // Stream stdout line-by-line in real-time
                process.OutputDataReceived += (sender, e) =>
                {
                    if (e.Data == null) return;
                    var line = e.Data.Trim();
                    if (string.IsNullOrWhiteSpace(line)) return;

                    stdout.AppendLine(line);
                    Log(line);

                    // Filter noisy connection/auth lines — don't show in UI
                    if (line.Contains("Searching for host") ||
                        line.Contains("Connecting to host") ||
                        line.Contains("Authenticating") ||
                        line.Contains("Using username") ||
                        line.Contains("Authenticating with") ||
                        line.Contains("Authenticated") ||
                        line.Contains("Starting the session") ||
                        line.Contains("Session started") ||
                        line.Contains("Active session") ||
                        line.Contains("WARNING!") ||
                        line.Contains("batch") ||
                        line.Contains("confirm") ||
                        line.Contains("transfer") ||
                        line.Contains("Using configured") ||
                        line.Contains("echo") ||
                        line.Contains("Transfer Settings") ||
                        line.Contains("Synchronization options") ||
                        line.Contains("factory defaults") ||
                        line.Contains("=>")) // "Local ... => Remote ..." comparison lines
                    {
                        return; // log only, don't show in UI
                    }

                    progressCallback?.Invoke(line);
                };

                process.ErrorDataReceived += (sender, e) =>
                {
                    if (e.Data == null) return;
                    var line = e.Data.Trim();
                    if (string.IsNullOrWhiteSpace(line)) return;

                    stderr.AppendLine(line);
                    Log($"[ERROR] {line}");
                    progressCallback?.Invoke($"⚠ {line}");
                };

                process.EnableRaisingEvents = true;
                process.Exited += (_, _) => tcs.TrySetResult(true);

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                // Wait for process to exit
                await tcs.Task;
                process.WaitForExit(); // ensure exit code is set

                var stdoutStr = stdout.ToString();
                var stderrStr  = stderr.ToString();

                // If nothing was shown (no files to sync)
                if (stdoutStr.Contains("Nothing to synchronize"))
                {
                    Log("No files to synchronize");
                    progressCallback?.Invoke("Nothing to synchronize.");
                }

                // Log the exit code
                Log($"Exit code: {process.ExitCode}");
                Log($"Max roundtrip: {(stdoutStr.Contains("Max roundtrip") ? stdoutStr.Split('\n').FirstOrDefault(l => l.Contains("Max roundtrip"))?.Trim() ?? "?" : "?")}");
                Log($"WinSCP exited with code {process.ExitCode}");

                // Check exit code - WinSCP returns 0 on complete success, non-zero if there were any errors
                // But it still performs the sync, so we report partial success
                if (process.ExitCode != 0)
                {
                    // First check for fatal WinSCP errors that mean NO sync happened at all
                    var hasFatalError = stdoutStr.Contains("Invalid access to memory") ||
                                       stdoutStr.Contains("Cannot initialize SFTP protocol") ||
                                       stdoutStr.Contains("Connection has been unexpectedly closed") ||
                                       stdoutStr.Contains("Host key wasn't verified");
                    
                    // Check for connection errors (network issues, server unavailable, etc.)
                    var hasConnectionError = stdoutStr.Contains("Network error:") ||
                                            stdoutStr.Contains("Software caused connection abort") ||
                                            stdoutStr.Contains("Connection refused") ||
                                            stdoutStr.Contains("Connection timed out") ||
                                            stdoutStr.Contains("Authentication failed");
                    
                    if (hasFatalError)
                    {
                        var errorMsg = $"WinSCP crashed during sync (exit code {process.ExitCode}). No files were transferred. Check log for details.";
                        Log($"❌ {errorMsg}");
                        progressCallback?.Invoke($"❌ {errorMsg}");
                        throw new Exception(errorMsg);
                    }
                    
                    if (hasConnectionError)
                    {
                        var errorMsg = $"Connection to server failed (exit code {process.ExitCode}). The server may be busy or unreachable. Wait a moment and try again.";
                        Log($"❌ {errorMsg}");
                        progressCallback?.Invoke($"❌ {errorMsg}");
                        throw new Exception(errorMsg);
                    }
                    
                    // Check if errors are ignorable (access denied on file operations, typically on non-existent or locked files)
                    var hasIgnorableErrors = false;
                    if (stdoutStr.Contains("Error deleting file") && stdoutStr.Contains("Access is denied"))
                    {
                        hasIgnorableErrors = true;
                        Log("ℹ Note: Some files couldn't be deleted (may already be deleted or locked), but sync proceeded");
                    }
                    
                    var hasSyncMessage = stdoutStr.Contains("Synchronizing") || 
                                       stdoutStr.Contains("transferred") ||
                                       stdoutStr.Contains("deleted");
                    
                    if (hasSyncMessage && hasIgnorableErrors)
                    {
                        Log("✓ Sync completed successfully!");
                        progressCallback?.Invoke("✓ Sync completed successfully!");
                    }
                    else if (hasSyncMessage)
                    {
                        Log("⚠ WinSCP completed with some errors, but files were transferred");
                        progressCallback?.Invoke("✓ Sync completed (with warnings - some files may not have been synced)");
                        Log("Note: Check the log above for which files had issues");
                    }
                    else
                    {
                        throw new Exception($"WinSCP exited with code {process.ExitCode}. Check log for details.");
                    }
                }
            }
            finally
            {
                // Clear the process reference when done
                _currentProcess = null;
            }
        }
    }

    /// <summary>
    /// Stops the current transfer by terminating the WinSCP process
    /// </summary>
    public void StopTransfer()
    {
        if (_currentProcess != null && !_currentProcess.HasExited)
        {
            try
            {
                Log("⏹ Stopping current sync process...");
                _currentProcess.Kill();
                _currentProcess.WaitForExit();
                Log("Transfer stopped");
            }
            catch (Exception ex)
            {
                Log($"Error stopping transfer: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Finds WinSCP executable in common locations or uses configured path
    /// Accepts both folder path (e.g., "D:/Progz/dev/WinSCP") and full file path (e.g., "D:/Progz/dev/WinSCP/winscp.com")
    /// </summary>
    private string? FindWinScpExecutable()
    {
        // First, check if a path was provided in config
        if (!string.IsNullOrEmpty(_winscpPath))
        {
            // If it's a folder, append winscp.com
            string exePath = _winscpPath;
            if (Directory.Exists(_winscpPath))
            {
                exePath = Path.Combine(_winscpPath, "winscp.com");
                Log($"Config path is a folder, appending winscp.com: {exePath}");
            }

            if (File.Exists(exePath))
            {
                Log($"Using WinSCP from config path: {exePath}");
                return exePath;
            }
            else
            {
                Log($"Warning: WinSCP path in config does not exist: {exePath}");
            }
        }

        // Check PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator))
            {
                var exePath = Path.Combine(dir, "winscp.com");
                if (File.Exists(exePath))
                {
                    Log($"Found WinSCP in PATH: {exePath}");
                    return exePath;
                }
            }
        }

        // Check common installation paths
        var commonPaths = new[]
        {
            @"C:\Program Files\WinSCP\winscp.com",
            @"C:\Program Files (x86)\WinSCP\winscp.com",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"WinSCP\winscp.com"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"WinSCP\winscp.com")
        };

        foreach (var path in commonPaths)
        {
            if (File.Exists(path))
            {
                Log($"Found WinSCP in common installation path: {path}");
                return path;
            }
        }

        Log("WinSCP executable not found in PATH or common installation locations");
        return null;
    }

    private void Log(string message)
    {
        var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
        var exeDir = Path.GetDirectoryName(exePath) ?? Directory.GetCurrentDirectory();
        var logPath = Path.Combine(exeDir, "wsync.log");

        try
        {
            File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] [WinScpService] {message}\n");
        }
        catch
        {
            // Ignore logging errors
        }
    }

    /// <summary>
    /// Removes ReadOnly attributes from all .git/objects files to allow deletion during sync
    /// Does NOT delete files - just removes the attribute that prevents deletion
    /// </summary>
    private Task RemoveReadOnlyAttributesAsync(Action<string>? progressCallback = null)
    {
        try
        {
            var gitObjectsPath = Path.Combine(_localPath, ".git", "objects");
            
            if (!Directory.Exists(gitObjectsPath))
            {
                return Task.CompletedTask; // No .git/objects folder
            }

            var objectFiles = Directory.GetFiles(gitObjectsPath, "*", SearchOption.AllDirectories);
            var modifiedCount = 0;
            
            foreach (var filePath in objectFiles)
            {
                try
                {
                    var fileInfo = new FileInfo(filePath);
                    if ((fileInfo.Attributes & FileAttributes.ReadOnly) != 0)
                    {
                        fileInfo.Attributes &= ~FileAttributes.ReadOnly;
                        modifiedCount++;
                    }
                }
                catch (Exception ex)
                {
                    Log($"Could not remove ReadOnly from {filePath}: {ex.Message}");
                }
            }
            
            if (modifiedCount > 0)
            {
                Log($"Removed ReadOnly attribute from {modifiedCount} .git/objects files");
            }

            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            Log($"Error removing ReadOnly attributes: {ex.Message}");
            return Task.CompletedTask;
        }
    }
}
