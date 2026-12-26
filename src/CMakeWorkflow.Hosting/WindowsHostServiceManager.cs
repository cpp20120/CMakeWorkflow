namespace CMakeWorkflow.Host;

internal static class WindowsHostServiceManager
{
    internal static void ValidateAccount(string? account)
    {
        if (string.IsNullOrWhiteSpace(account) || account.Any(char.IsControl) ||
            account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase) ||
            account.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase) ||
            account.Equals("LocalService", StringComparison.OrdinalIgnoreCase) ||
            account.Equals("NetworkService", StringComparison.OrdinalIgnoreCase) ||
            account.StartsWith("NT AUTHORITY\\", StringComparison.OrdinalIgnoreCase) ||
            account.StartsWith("NT SERVICE\\", StringComparison.OrdinalIgnoreCase) ||
            (!account.Contains('\\', StringComparison.Ordinal) && !account.Contains('@', StringComparison.Ordinal)))
        {
            throw new ArgumentException("Use an explicit dedicated non-elevated build account (DOMAIN\\user or user@domain), not a built-in service identity.");
        }
    }

    internal static async Task ExecuteAsync(string action, HostServiceDefinition? definition, string? account, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("SCM is available only on Windows.");
        }

        if (action == "install" && Console.IsInputRedirected)
        {
            throw new InvalidOperationException("Windows service registration requires an interactive credential prompt.");
        }

        // The script is fixed; untrusted paths and account names are passed as environment values, not code.
        // SCM registration uses a PSCredential entered interactively, never a password in argv or an environment variable.
        string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        Dictionary<string, string> env = new(StringComparer.OrdinalIgnoreCase)
        {
            ["CMWF_SERVICE_ACTION"] = action,
            ["CMWF_SERVICE_BINARY"] = definition?.RenderWindowsCommand() ?? "",
            ["CMWF_SERVICE_ACCOUNT"] = account ?? "",
            ["CMWF_SERVICE_MARKER"] = HostServiceDefinition.Ownership
        };
        HostServiceProcessResult result = await HostServiceProcess.RunAsync(powershell,
            ["-NoLogo", "-NoProfile", "-Command", Script], env, interactive: true, ct);
        HostServiceProcess.RequireSuccess(result, action);
    }

    internal const string Script = """
        $ErrorActionPreference = 'Stop'
        $name = 'CMakeWorkflow'
        $marker = $env:CMWF_SERVICE_MARKER
        $action = $env:CMWF_SERVICE_ACTION
        function Start-ManagedHost {
            Start-Service -Name $name
            (Get-Service -Name $name).WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromMinutes(3))
        }
        function Stop-ManagedHost {
            $oldService = Get-CimInstance -ClassName Win32_Service -Filter "Name='CMakeWorkflow'"
            $oldProcess = if ($oldService.ProcessId -gt 0) { Get-Process -Id $oldService.ProcessId -ErrorAction SilentlyContinue }
            Stop-Service -Name $name
            (Get-Service -Name $name).WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromMinutes(3))
            if ($null -ne $oldProcess -and -not $oldProcess.WaitForExit(180000)) { throw 'SCM stopped status did not coincide with process exit; inspect before restarting.' }
        }
        $existing = Get-CimInstance -ClassName Win32_Service -Filter "Name='CMakeWorkflow'"
        if ($action -eq 'install') {
            if ($null -ne $existing) { throw 'Service already exists. Use upgrade for a managed registration.' }
            $credential = Get-Credential -UserName $env:CMWF_SERVICE_ACCOUNT -Message 'Dedicated non-elevated CMakeWorkflow build account'
            if ($null -eq $credential -or $credential.UserName -ine $env:CMWF_SERVICE_ACCOUNT) { throw 'The supplied credential must match the requested account.' }
            New-Service -Name $name -BinaryPathName $env:CMWF_SERVICE_BINARY -DisplayName 'CMakeWorkflow Host' -Description $marker -StartupType Automatic -Credential $credential | Out-Null
            Start-ManagedHost
        } else {
            if ($null -eq $existing -or $existing.Description -cne $marker) { throw 'No CMakeWorkflow-managed SCM registration; refusing to modify an unrelated or manually installed service.' }
            if ($existing.StartName -match '^(LocalSystem|LocalService|NetworkService|SYSTEM)$|^(NT AUTHORITY|NT SERVICE)\\') { throw 'The managed service identity has drifted to a built-in account; refusing to operate.' }
            switch ($action) {
                'status' { Get-Service -Name $name | Format-Table Name, Status, StartType; break }
                'start' { Start-ManagedHost; break }
                'stop' { Stop-ManagedHost; break }
                'restart' { Stop-ManagedHost; Start-ManagedHost; break }
                'upgrade' {
                    Stop-ManagedHost
                    $result = Invoke-CimMethod -InputObject $existing -MethodName Change -Arguments @{PathName=$env:CMWF_SERVICE_BINARY}
                    if ($result.ReturnValue -ne 0) { throw ('SCM Change returned ' + $result.ReturnValue) }
                    Start-ManagedHost
                    break
                }
                'uninstall' {
                    Stop-ManagedHost
                    $result = Invoke-CimMethod -InputObject $existing -MethodName Delete
                    if ($result.ReturnValue -ne 0) { throw ('SCM Delete returned ' + $result.ReturnValue) }
                    break
                }
                default { throw 'Unknown service action.' }
            }
        }
        """;
}
