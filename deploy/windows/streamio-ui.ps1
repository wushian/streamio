# Windows PowerShell 5.1 and WPF. Screen layout and events only.
# streamio-config.ps1 reads and writes the settings. Every other action runs one of the .cmd files.
param([switch]$SelfTest, [switch]$Elevated)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$title = 'Streamio setup'
# Use the inbox modules even when launched through pwsh, like service-config.cmd.
$env:PSModulePath = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\Modules"
$configFile = Join-Path $root 'service-config.cmd'
$programs = @{ gateway = 'streamio-gateway.exe'; manager = 'streamio-session-manager.exe' }
$ui = @{}
$buttons = [Collections.Generic.List[object]]::new()
$tabs = @{ gateway = @{ Document = $null; Fields = @() }; manager = @{ Document = $null; Fields = @() } }
$values = $null
$report = $null
$running = $null
$loading = $false

$roleTab = @'
<TabItem Header="@TITLE@" x:Name="@ROLE@Tab">
  <DockPanel Margin="8">
    <TextBlock DockPanel.Dock="Top" x:Name="@ROLE@Path" TextWrapping="Wrap" Margin="0,0,0,6"/>
    <WrapPanel DockPanel.Dock="Top">
      <Button x:Name="@ROLE@Create" Content="Create from template"/>
      <Button x:Name="@ROLE@Validate" Content="Validate"/>
      <Button x:Name="@ROLE@Save" Content="Save"/>
      <Button x:Name="@ROLE@Reload" Content="Reload"/>
    </WrapPanel>
    <TextBlock DockPanel.Dock="Top" x:Name="@ROLE@Notice" TextWrapping="Wrap" Foreground="#9A4B00" Margin="0,2,0,6"/>
    <ScrollViewer VerticalScrollBarVisibility="Auto">
      <Grid x:Name="@ROLE@Fields" Margin="0,0,8,0">
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/>
        </Grid.ColumnDefinitions>
      </Grid>
    </ScrollViewer>
  </DockPanel>
</TabItem>
'@
$roleRow = @'
<DockPanel Margin="0,4,0,0">
  <WrapPanel DockPanel.Dock="Right">
    <Button x:Name="@ROLE@Install" Content="Install / Reinstall"/>
    <Button x:Name="@ROLE@Start" Content="Start"/>
    <Button x:Name="@ROLE@Stop" Content="Stop"/>
    <Button x:Name="@ROLE@Restart" Content="Restart"/>
    <Button x:Name="@ROLE@Check" Content="Check config"/>
  </WrapPanel>
  <TextBlock x:Name="@ROLE@State" TextWrapping="Wrap" VerticalAlignment="Center" Margin="0,0,8,0"/>
</DockPanel>
'@
$xaml = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="Streamio setup" Width="1040" Height="780" MinWidth="720" MinHeight="480" WindowStartupLocation="CenterScreen">
  <Window.Resources>
    <Style TargetType="Button"><Setter Property="Padding" Value="10,3"/><Setter Property="Margin" Value="0,0,6,4"/></Style>
    <Style TargetType="TextBox"><Setter Property="Padding" Value="2"/><Setter Property="VerticalContentAlignment" Value="Center"/></Style>
    <Style TargetType="PasswordBox"><Setter Property="Padding" Value="2"/><Setter Property="VerticalContentAlignment" Value="Center"/></Style>
    <Style x:Key="Caption" TargetType="TextBlock">
      <Setter Property="VerticalAlignment" Value="Center"/><Setter Property="Margin" Value="0,0,12,0"/>
    </Style>
    <Style x:Key="Hint" TargetType="TextBlock">
      <Setter Property="TextWrapping" Value="Wrap"/><Setter Property="Foreground" Value="#555555"/><Setter Property="Margin" Value="0,2,0,8"/>
    </Style>
  </Window.Resources>
  <Grid Margin="8">
    <Grid.RowDefinitions>
      <RowDefinition Height="3*" MinHeight="200"/><RowDefinition Height="6"/><RowDefinition Height="*" MinHeight="90"/>
    </Grid.RowDefinitions>
    <TabControl x:Name="Pages">
      <TabItem Header="Status">
        <DockPanel Margin="8">
          <WrapPanel DockPanel.Dock="Top">
            <Button x:Name="Refresh" Content="Refresh"/>
            <Button x:Name="SetUp" Content="Set up and start" FontWeight="Bold"/>
          </WrapPanel>
          <StackPanel DockPanel.Dock="Top" Margin="0,0,0,8">@ROWS@</StackPanel>
          <TextBlock DockPanel.Dock="Top" x:Name="StatusNotice" TextWrapping="Wrap" Foreground="#9A4B00" Margin="0,0,0,6"/>
          <DataGrid x:Name="Checks" AutoGenerateColumns="False" IsReadOnly="True" HeadersVisibility="Column"
                    GridLinesVisibility="Horizontal" HorizontalGridLinesBrush="#DDDDDD" HorizontalScrollBarVisibility="Disabled">
            <DataGrid.Columns>
              <DataGridTextColumn Header="State" Binding="{Binding State}" Width="60">
                <DataGridTextColumn.ElementStyle>
                  <Style TargetType="TextBlock">
                    <Setter Property="FontWeight" Value="Bold"/><Setter Property="Margin" Value="4,2"/>
                    <Style.Triggers>
                      <DataTrigger Binding="{Binding State}" Value="ok"><Setter Property="Foreground" Value="#1B6E32"/></DataTrigger>
                      <DataTrigger Binding="{Binding State}" Value="warn"><Setter Property="Foreground" Value="#9A4B00"/></DataTrigger>
                      <DataTrigger Binding="{Binding State}" Value="fail"><Setter Property="Foreground" Value="#B3161B"/></DataTrigger>
                    </Style.Triggers>
                  </Style>
                </DataGridTextColumn.ElementStyle>
              </DataGridTextColumn>
              <DataGridTextColumn Header="Scope" Binding="{Binding Scope}" Width="80"/>
              <DataGridTextColumn Header="Item" Binding="{Binding Item}" Width="140"/>
              <DataGridTextColumn Header="Details" Binding="{Binding Text}" Width="*">
                <DataGridTextColumn.ElementStyle>
                  <Style TargetType="TextBlock"><Setter Property="TextWrapping" Value="Wrap"/><Setter Property="Margin" Value="4,2"/></Style>
                </DataGridTextColumn.ElementStyle>
              </DataGridTextColumn>
            </DataGrid.Columns>
          </DataGrid>
        </DockPanel>
      </TabItem>
      <TabItem Header="General">
        <ScrollViewer VerticalScrollBarVisibility="Auto">
          <StackPanel Margin="8" MaxWidth="700" HorizontalAlignment="Left">
            <TextBlock x:Name="GeneralPath" TextWrapping="Wrap" Margin="0,0,0,6"/>
            <TextBlock x:Name="GeneralNotice" TextWrapping="Wrap" Foreground="#9A4B00" Margin="0,0,0,6"/>
            <TextBlock Text="Gateway port"/>
            <TextBox x:Name="GatewayPort" Width="120" HorizontalAlignment="Left" AutomationProperties.Name="Gateway port"/>
            <TextBlock Style="{StaticResource Hint}" Text="Must differ from the session manager port. 9001 to 9999 are reserved for desktops."/>
            <TextBlock Text="Session manager port"/>
            <TextBox x:Name="ManagerPort" Width="120" HorizontalAlignment="Left" Margin="0,0,0,8" AutomationProperties.Name="Session manager port"/>
            <TextBlock Text="Local development port"/>
            <TextBox x:Name="LocalPort" Width="120" HorizontalAlignment="Left" Margin="0,0,0,8" AutomationProperties.Name="Local development port"/>
            <TextBlock Text="Clients allowed by the gateway firewall rule"/>
            <TextBox x:Name="Clients" Width="260" HorizontalAlignment="Left" AutomationProperties.Name="Clients"/>
            <TextBlock Style="{StaticResource Hint}" Text="LocalSubnet, an IPv4 address or an IPv4 subnet such as 192.0.2.0/24. This is only the default on the Firewall tab."/>
            <TextBlock Text="Roles on this host"/>
            <WrapPanel Margin="0,2,0,8">
              <CheckBox x:Name="RoleGateway" Content="Gateway" Margin="0,0,16,0"/>
              <CheckBox x:Name="RoleManager" Content="Session manager"/>
            </WrapPanel>
            <TextBlock Text="Windows services to start first"/>
            <TextBox x:Name="Dependencies" AutomationProperties.Name="Windows services to start first"/>
            <TextBlock Style="{StaticResource Hint}" Text="Optional. Names of existing services such as PostgreSQL or Redis, separated by one space. They are started, never installed or enabled."/>
            <TextBlock Text="Data directory (read only)"/>
            <TextBox x:Name="DataPath" IsReadOnly="True" Background="#F0F0F0" Margin="0,0,0,10" AutomationProperties.Name="Data directory"/>
            <WrapPanel>
              <Button x:Name="GeneralSave" Content="Save"/>
              <Button x:Name="GeneralReload" Content="Reload"/>
            </WrapPanel>
            <TextBlock Style="{StaticResource Hint}" Text="After changing a port, reinstall the service on the Status tab, then update the URLs in the role settings and any firewall rule."/>
          </StackPanel>
        </ScrollViewer>
      </TabItem>
      @TABS@
      <TabItem Header="Firewall">
        <ScrollViewer VerticalScrollBarVisibility="Auto">
          <StackPanel Margin="8" MaxWidth="760" HorizontalAlignment="Left">
            <GroupBox Header="Gateway - browser clients to this host" Padding="8" Margin="0,0,0,10">
              <StackPanel>
                <TextBlock x:Name="FirewallGatewayState" TextWrapping="Wrap" Margin="0,0,0,8"/>
                <WrapPanel>
                  <TextBlock Style="{StaticResource Caption}" Text="Port"/>
                  <TextBox x:Name="FirewallGatewayPort" Width="70" Margin="0,0,16,4" AutomationProperties.Name="Gateway firewall port"/>
                  <TextBlock Style="{StaticResource Caption}" Text="Allowed clients"/>
                  <TextBox x:Name="FirewallClients" Width="180" Margin="0,0,16,4" AutomationProperties.Name="Allowed clients"/>
                  <Button x:Name="FirewallGatewayAdd" Content="Add / Replace"/>
                  <Button x:Name="FirewallGatewayRemove" Content="Remove"/>
                </WrapPanel>
              </StackPanel>
            </GroupBox>
            <GroupBox Header="Session manager - a gateway on another host to this host" Padding="8">
              <StackPanel>
                <TextBlock x:Name="FirewallManagerState" TextWrapping="Wrap" Margin="0,0,0,8"/>
                <WrapPanel>
                  <TextBlock Style="{StaticResource Caption}" Text="Port"/>
                  <TextBox x:Name="FirewallManagerPort" Width="70" Margin="0,0,16,4" AutomationProperties.Name="Session manager firewall port"/>
                  <TextBlock Style="{StaticResource Caption}" Text="Gateway IPv4 address"/>
                  <TextBox x:Name="FirewallGatewayAddress" Width="180" Margin="0,0,16,4" AutomationProperties.Name="Gateway IPv4 address"/>
                  <Button x:Name="FirewallManagerAdd" Content="Add / Replace"/>
                  <Button x:Name="FirewallManagerRemove" Content="Remove"/>
                </WrapPanel>
                <TextBlock Style="{StaticResource Hint}" Text="Not needed when the gateway runs on this host."/>
              </StackPanel>
            </GroupBox>
          </StackPanel>
        </ScrollViewer>
      </TabItem>
      <TabItem Header="Logs">
        <DockPanel Margin="8">
          <WrapPanel DockPanel.Dock="Top">
            <ComboBox x:Name="LogRole" SelectedIndex="0" Width="110" Margin="0,0,6,4" AutomationProperties.Name="Log role">
              <ComboBoxItem Content="gateway"/><ComboBoxItem Content="manager"/>
            </ComboBox>
            <ComboBox x:Name="LogFile" SelectedIndex="0" Width="160" Margin="0,0,6,4" AutomationProperties.Name="Log file">
              <ComboBoxItem Content="service-stderr.log"/><ComboBoxItem Content="service-stdout.log"/>
            </ComboBox>
            <Button x:Name="LogRefresh" Content="Refresh"/>
            <CheckBox x:Name="LogFollow" Content="Update every 2 seconds" VerticalAlignment="Center" Margin="6,0,0,4"/>
          </WrapPanel>
          <TextBlock DockPanel.Dock="Top" x:Name="LogPath" TextWrapping="Wrap" Margin="0,0,0,4"/>
          <TextBox x:Name="LogText" IsReadOnly="True" FontFamily="Consolas" VerticalContentAlignment="Top"
                   HorizontalScrollBarVisibility="Auto" VerticalScrollBarVisibility="Auto" AutomationProperties.Name="Log"/>
        </DockPanel>
      </TabItem>
    </TabControl>
    <GridSplitter Grid.Row="1" HorizontalAlignment="Stretch" Background="Transparent"/>
    <DockPanel Grid.Row="2">
      <TextBlock DockPanel.Dock="Top" x:Name="Activity" Text="Ready" Margin="0,0,0,4"/>
      <TextBox x:Name="Output" IsReadOnly="True" FontFamily="Consolas" TextWrapping="Wrap" VerticalContentAlignment="Top"
               VerticalScrollBarVisibility="Auto" AutomationProperties.Name="Output"/>
    </DockPanel>
  </Grid>
</Window>
'@

# ---- messages ----

function Show-Notice([string]$Text, [string]$Icon = 'Warning') {
    if ($SelfTest) { throw $Text }
    [void][Windows.MessageBox]::Show($ui.Window, $Text, $title, 'OK', $Icon)
}

function Confirm-Choice([string]$Text) {
    if ($SelfTest) { throw $Text }
    [Windows.MessageBox]::Show($ui.Window, $Text, $title, 'YesNo', 'Warning', 'No') -eq 'Yes'
}

function Add-Output([string]$Text) {
    if ($ui.Output.Text.Length -gt 400000) { $ui.Output.Text = $ui.Output.Text.Substring(200000) }
    $ui.Output.AppendText("$Text`r`n")
    $ui.Output.ScrollToEnd()
}

function Invoke-Safely([scriptblock]$Block) {
    # An exception that leaves an event handler would close the window.
    try { & $Block | Out-Null }
    catch {
        if ($SelfTest) { throw }
        Add-Output "[ERROR] $($_.Exception.Message)"
        Show-Notice $_.Exception.Message
    }
}

# ---- running the .cmd files ----

function Set-Busy([string]$Text) {
    foreach ($button in $buttons) { $button.IsEnabled = !$Text }
    $ui.Activity.Text = if ($Text) { "Running $Text" } else { 'Ready' }
}

function Start-Action([string]$File, [string[]]$Tokens, [scriptblock]$OnDone) {
    if ($running) { throw 'Another action is still running.' }
    if ($File -cnotin 'start-streamio.cmd', 'service-control.cmd', 'install-service.cmd', 'add-firewall-rule.cmd', 'remove-firewall-rule.cmd') {
        throw 'Unsupported action.'
    }
    # Callers pass fixed words or validated values. Refuse anything else that cmd could interpret.
    foreach ($token in $Tokens) { if ($token -cnotmatch '^[A-Za-z0-9./]+\z') { throw 'Unsupported action argument.' } }
    $label = "$File $($Tokens -join ' ')".Trim()
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:SystemRoot 'System32\cmd.exe'))
    $start.Arguments = '/d /v:off /s /c ""{0}" {1} 2>&1"' -f (Join-Path $root $File), ($Tokens -join ' ')
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    try { $start.StandardOutputEncoding = [Text.Encoding]::GetEncoding((Get-Culture).TextInfo.OEMCodePage) }
    catch { $start.StandardOutputEncoding = [Text.Encoding]::Default }
    $start.EnvironmentVariables['STREAMIO_NO_PAUSE'] = '1'
    $start.EnvironmentVariables['RUN_CONSOLE_NO_PAUSE'] = '1'
    $process = [Diagnostics.Process]::Start($start)
    $process.StandardInput.Close()
    $script:running = @{
        Label = $label; Process = $process; OnDone = $OnDone; Ended = $false
        Task = $process.StandardOutput.ReadLineAsync(); Lines = [Collections.Generic.List[string]]::new()
    }
    Set-Busy $label
    Add-Output "> $label"
    $ui.ActionTimer.Start()
}

function Update-Action {
    # Poll on the UI thread. Process output events would arrive on threads without a runspace.
    $action = $running
    if (!$action) { $ui.ActionTimer.Stop(); return }
    for ($i = 0; $i -lt 500 -and !$action.Ended -and $action.Task.IsCompleted; $i++) {
        $line = if ($action.Task.IsFaulted) { $null } else { $action.Task.Result }
        if ($null -eq $line) { $action.Ended = $true; break }
        $action.Lines.Add($line)
        if (!$line.StartsWith('STREAMIO-REPORT ', [StringComparison]::Ordinal)) { Add-Output $line }
        $action.Task = $action.Process.StandardOutput.ReadLineAsync()
    }
    if (!$action.Ended -or !$action.Process.HasExited) { return }
    $ui.ActionTimer.Stop()
    $code = $action.Process.ExitCode
    $action.Process.Dispose()
    $script:running = $null
    Set-Busy ''
    Add-Output "Finished $($action.Label) with exit code $code"
    & $action.OnDone $code $action.Lines
}

function Start-Refresh {
    Start-Action 'start-streamio.cmd' @('check', 'json') {
        param($code, $lines)
        # Exit code 1 only means that a check failed. The report is still complete.
        Show-Report $lines $code
        Update-Settings
    }
}

# ---- status ----

function Get-RoleReport([string]$Role) {
    if ($report) { $report.roles | Where-Object { $_.role -eq $Role } | Select-Object -First 1 }
}

function Show-Report([string[]]$Lines, [int]$Code) {
    $script:report = $null
    $prefix = 'STREAMIO-REPORT '
    $line = $Lines | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) } | Select-Object -Last 1
    if ($line) {
        try {
            $parsed = $line.Substring($prefix.Length) | ConvertFrom-Json
            if ($parsed.version -eq 1) { $script:report = $parsed }
        } catch { $script:report = $null }
    }
    $rows = @(if ($report) {
        foreach ($check in $report.checks) { [pscustomobject]@{ State = $check.State; Scope = 'host'; Item = $check.Id; Text = $check.Text } }
        foreach ($entry in $report.roles) {
            foreach ($check in $entry.checks) {
                [pscustomobject]@{ State = $check.State; Scope = $entry.role; Item = $check.Id; Text = $check.Text }
            }
        }
    } else {
        $errors = @($Lines | Where-Object { $_ -match '^\[ERROR\]' })
        if (!$errors.Count) { $errors = @("The check ended with exit code $Code and no report. See the output below.") }
        foreach ($text in $errors) { [pscustomobject]@{ State = 'fail'; Scope = 'host'; Item = 'report'; Text = $text } }
    })
    $ui.Checks.ItemsSource = $rows
    $ui.StatusNotice.Text = if ($report) { '' } else {
        'The status could not be read. Correct service-config.cmd on the General tab, then press Refresh.'
    }
    foreach ($role in 'gateway', 'manager') {
        $entry = Get-RoleReport $role
        $rule = $null
        if ($entry) {
            $ui["${role}State"].Text = "$($entry.service) - $($entry.status) - TCP $($entry.port)`n$($entry.config)"
            $rule = $entry.checks | Where-Object { $_.Id -eq 'firewall' } | Select-Object -First 1
        } elseif ($report) { $ui["${role}State"].Text = "$role - not selected under Roles on the General tab" }
        else { $ui["${role}State"].Text = "$role - unknown" }
        $target = if ($role -eq 'gateway') { $ui.FirewallGatewayState } else { $ui.FirewallManagerState }
        $target.Text = if ($rule) { "[$($rule.State)] $($rule.Text)" } else { 'Rule state unknown' }
    }
}

function Invoke-RoleAction([string]$Role, [string]$Action) {
    $entry = Get-RoleReport $Role
    $installed = !$entry -or $entry.status -ne 'Missing'
    $effect = if ($Role -eq 'manager') { 'All managed desktop streams on this host will end.' } else { 'Connected browsers will be interrupted.' }
    if ($installed -and $Action -in 'install', 'stop', 'restart') {
        $verb = @{ install = 'Reinstall'; stop = 'Stop'; restart = 'Restart' }[$Action]
        if (!(Confirm-Choice "$verb the $Role service? $effect")) { return }
    }
    if ($Action -eq 'install') { Start-Action 'install-service.cmd' @($Role) { Start-Refresh } }
    else { Start-Action 'service-control.cmd' @($Action, $Role) { Start-Refresh } }
}

function Start-SetUp {
    # Leave an invalid role list to start-streamio.cmd, which explains it.
    $roles = @()
    if ($values -and (Test-ServiceConfigValue 'STREAMIO_ROLES' $values['STREAMIO_ROLES'])) { $roles = $values['STREAMIO_ROLES'].Split(' ') }
    Start-Action 'start-streamio.cmd' $roles {
        param($code)
        if ($code -eq 2) {
            Update-Settings
            Show-Notice 'Some settings are missing or not valid. Fill them in on the Gateway and Manager tabs, save, then press Set up and start again.' 'Information'
        }
        Start-Refresh
    }
}

# ---- General and Firewall ----

function Show-General($Current) {
    $script:values = $Current
    $ui.GeneralPath.Text = $configFile
    $ui.GeneralNotice.Text = ''
    $ui.GatewayPort.Text = $Current['GATEWAY_PORT']
    $ui.ManagerPort.Text = $Current['SESSION_MANAGER_PORT']
    $ui.LocalPort.Text = $Current['STREAMIO_LOCAL_PORT']
    $ui.Clients.Text = $Current['STREAMIO_CLIENTS']
    $ui.Dependencies.Text = $Current['STREAMIO_DEPENDENCY_SERVICES']
    $ui.DataPath.Text = $Current['STREAMIO_DATA']
    # An older site file has no role line. start-streamio.cmd then handles both roles.
    $roles = if ($Current['STREAMIO_ROLES']) { $Current['STREAMIO_ROLES'].Split(' ') } else { 'gateway', 'manager' }
    $ui.RoleGateway.IsChecked = 'gateway' -in $roles
    $ui.RoleManager.IsChecked = 'manager' -in $roles
    $ui.FirewallGatewayPort.Text = $Current['GATEWAY_PORT']
    $ui.FirewallClients.Text = $Current['STREAMIO_CLIENTS']
    $ui.FirewallManagerPort.Text = $Current['SESSION_MANAGER_PORT']
}

function Get-GeneralChanges {
    $roles = @(if ($ui.RoleGateway.IsChecked) { 'gateway' }; if ($ui.RoleManager.IsChecked) { 'manager' }) -join ' '
    $shown = @{
        GATEWAY_PORT = $ui.GatewayPort.Text.Trim(); SESSION_MANAGER_PORT = $ui.ManagerPort.Text.Trim()
        STREAMIO_LOCAL_PORT = $ui.LocalPort.Text.Trim(); STREAMIO_CLIENTS = $ui.Clients.Text.Trim()
        STREAMIO_ROLES = $roles; STREAMIO_DEPENDENCY_SERVICES = $ui.Dependencies.Text.Trim()
    }
    # Leave untouched lines alone. An empty value may be a missing line, so write it once.
    $changes = @{}
    foreach ($key in $shown.Keys) {
        if (!$values[$key] -or ![string]::Equals($shown[$key], $values[$key], [StringComparison]::Ordinal)) { $changes[$key] = $shown[$key] }
    }
    $changes
}

function Open-General {
    try { Show-General (Get-ServiceConfigValues $configFile) }
    catch {
        $script:values = $null
        $ui.GeneralPath.Text = $configFile
        $ui.GeneralNotice.Text = "$($_.Exception.Message) Correct the file in a text editor, then press Reload."
    }
}

function Save-General {
    if (!$values) { throw 'service-config.cmd could not be read. Correct it in a text editor, then press Reload.' }
    Set-ServiceConfigValues $configFile (Get-GeneralChanges)
    Add-Output "Saved $configFile"
    Open-General
    foreach ($role in 'gateway', 'manager') { if (!$tabs[$role].Document) { Open-Role $role } }
    Start-Refresh
}

function Add-FirewallRule([string]$Role) {
    if ($Role -eq 'gateway') {
        $port = $ui.FirewallGatewayPort.Text.Trim()
        $remote = $ui.FirewallClients.Text.Trim()
        $other = if ($values) { @{ SESSION_MANAGER_PORT = $values['SESSION_MANAGER_PORT'] } }
        if (!(Test-ServiceConfigValue 'GATEWAY_PORT' $port $other)) { throw 'Enter a gateway port that is not used by the session manager or desktops.' }
        if (!(Test-ServiceConfigValue 'STREAMIO_CLIENTS' $remote)) { throw 'Enter LocalSubnet, an IPv4 address or an IPv4 subnet.' }
        if (!(Confirm-Choice "Allow $remote to connect to TCP $port on this host (Domain and Private networks)?")) { return }
        Start-Action 'add-firewall-rule.cmd' @($port, $remote) { Start-Refresh }
    } else {
        $port = $ui.FirewallManagerPort.Text.Trim()
        $remote = $ui.FirewallGatewayAddress.Text.Trim()
        if (!(Test-ServiceConfigValue 'SESSION_MANAGER_PORT' $port)) { throw 'Enter a valid session manager port.' }
        if (!(Test-ServiceConfigValue 'STREAMIO_CLIENTS' $remote) -or $remote -eq 'LocalSubnet' -or $remote.Contains('/')) {
            throw 'Enter the single IPv4 address of the gateway.'
        }
        if (!(Confirm-Choice "Allow $remote to connect to TCP $port and to the desktop ports 9001 to 9999 on this host (Domain and Private networks)?")) { return }
        Start-Action 'add-firewall-rule.cmd' @('manager', $remote, $port) { Start-Refresh }
    }
}

function Remove-FirewallRule([string]$Role) {
    if (!(Confirm-Choice "Remove the $Role firewall rules? Remote connections that need them will stop working.")) { return }
    Start-Action 'remove-firewall-rule.cmd' @($Role) { Start-Refresh }
}

# ---- role settings ----

function Get-RoleFile([string]$Role, [string]$Leaf) {
    # Only files below the configured data directory are ever opened.
    if (!$values -or !$values['STREAMIO_DATA']) { return }
    Join-Path (Join-Path $values['STREAMIO_DATA'] $Role) $Leaf
}

function Set-FieldState($Field) {
    $Field.State.Text = if ($Field.Dirty) { 'Changed' }
        elseif (Get-EnvValue $Field.Document $Field.Key) { "$(Format-MaskedValue '') stored" }
        else { 'Not set' }
}

function Set-FieldVisible($Field, [bool]$Visible) {
    $script:loading = $true
    try {
        if ($Visible) {
            # An untouched secret reaches the screen only here, at the user's request.
            $Field.Box.Text = if ($Field.Dirty) { $Field.Secret.Password } else { "$(Get-EnvValue $Field.Document $Field.Key)" }
            $Field.Secret.Password = ''
        } else {
            $Field.Secret.Password = if ($Field.Dirty) { $Field.Box.Text } else { '' }
            $Field.Box.Text = ''
        }
        $Field.Box.Visibility = if ($Visible) { 'Visible' } else { 'Collapsed' }
        $Field.Secret.Visibility = if ($Visible) { 'Collapsed' } else { 'Visible' }
        $Field.Toggle.Content = if ($Visible) { 'Hide' } else { 'Show' }
    } finally { $script:loading = $false }
}

function Set-FieldDirty($Field) {
    if ($loading) { return }
    $Field.Dirty = $true
    Set-FieldState $Field
}

function Add-FieldRow($Panel, $Left, $Middle, $Right) {
    $Panel.RowDefinitions.Add([Windows.Controls.RowDefinition]@{ Height = 'Auto' })
    $column = 0
    foreach ($control in $Left, $Middle, $Right) {
        if ($control) {
            [Windows.Controls.Grid]::SetRow($control, $Panel.RowDefinitions.Count - 1)
            [Windows.Controls.Grid]::SetColumn($control, $column)
            [void]$Panel.Children.Add($control)
        }
        $column++
    }
}

function New-Field($Document, $Definition, $Panel) {
    $field = @{ Key = $Definition.Key; Kind = $Definition.Kind; Masked = $Definition.Masked; Document = $Document; Dirty = $false }
    $stored = "$(Get-EnvValue $Document $field.Key)"
    $caption = [Windows.Controls.TextBlock]@{ Text = $field.Key + $(if ($Definition.Required) { ' *' }); Margin = '0,8,12,4'; VerticalAlignment = 'Top' }
    $right = [Windows.Controls.StackPanel]@{ Orientation = 'Horizontal'; Margin = '6,4,0,4' }
    if ($field.Kind -eq 'users') {
        # A DataTable gives the grid editable, new and deleted rows.
        $table = [Data.DataTable]::new()
        [void]$table.Columns.Add('sub', [string])
        [void]$table.Columns.Add('sid', [string])
        try { foreach ($row in @(ConvertFrom-WindowsUsers $stored)) { [void]$table.Rows.Add($row.sub, $row.sid) } }
        catch { $field.Problem = "$($_.Exception.Message) The stored text is kept until you add a row here." }
        $grid = [Windows.Controls.DataGrid]@{
            AutoGenerateColumns = $false; CanUserAddRows = $true; CanUserDeleteRows = $true; MinHeight = 90; MaxHeight = 260; Margin = '0,4'
        }
        foreach ($column in @('sub', 'OIDC subject (sub)', 1), @('sid', 'Windows account SID (sid)', 2)) {
            $grid.Columns.Add([Windows.Controls.DataGridTextColumn]@{
                Header = $column[1]; Binding = [Windows.Data.Binding]::new($column[0])
                Width = [Windows.Controls.DataGridLength]::new($column[2], 'Star')
            })
        }
        $grid.ItemsSource = $table.DefaultView
        [Windows.Automation.AutomationProperties]::SetName($grid, $field.Key)
        $field.Table = $table
        $field.Grid = $grid
        Add-FieldRow $Panel $caption $grid $null
        return $field
    }
    $field.Box = [Windows.Controls.TextBox]@{ Margin = '0,4'; Tag = $field }
    [Windows.Automation.AutomationProperties]::SetName($field.Box, $field.Key)
    if ($field.Masked) {
        $field.Secret = [Windows.Controls.PasswordBox]@{ Margin = '0,4'; Tag = $field }
        [Windows.Automation.AutomationProperties]::SetName($field.Secret, $field.Key)
        $field.Toggle = [Windows.Controls.Primitives.ToggleButton]@{ Content = 'Show'; Padding = '8,2'; Margin = '0,0,6,0'; Tag = $field }
        $field.State = [Windows.Controls.TextBlock]@{ VerticalAlignment = 'Center'; MinWidth = 100 }
        $field.Box.Visibility = 'Collapsed'
        $field.Box.Add_TextChanged({ Invoke-Safely { Set-FieldDirty $this.Tag } })
        $field.Secret.Add_PasswordChanged({ Invoke-Safely { Set-FieldDirty $this.Tag } })
        $field.Toggle.Add_Checked({ Invoke-Safely { Set-FieldVisible $this.Tag $true } })
        $field.Toggle.Add_Unchecked({ Invoke-Safely { Set-FieldVisible $this.Tag $false } })
        [void]$right.Children.Add($field.Toggle)
        if ($field.Kind -eq 'secret') {
            $generate = [Windows.Controls.Button]@{ Content = 'Generate'; Padding = '8,2'; Margin = '0,0,6,0'; Tag = $field }
            $generate.Add_Click({ Invoke-Safely { Set-FieldSecret $this.Tag (New-StreamioSecret) } })
            [void]$right.Children.Add($generate)
        }
        [void]$right.Children.Add($field.State)
        $both = [Windows.Controls.Grid]::new()
        [void]$both.Children.Add($field.Secret)
        [void]$both.Children.Add($field.Box)
        Set-FieldState $field
        Add-FieldRow $Panel $caption $both $right
        if ($field.Key -eq 'VDI_SECRET') {
            Add-FieldRow $Panel $null ([Windows.Controls.TextBlock]@{
                Text = 'The gateway and every session manager need the same VDI_SECRET.'; Foreground = '#555555'; TextWrapping = 'Wrap' }) $null
        }
    } else {
        $field.Box.Text = $stored
        if ($field.Kind -eq 'uuid') { $field.Box.IsReadOnly = $true; $field.Box.Background = '#F0F0F0' }
        Add-FieldRow $Panel $caption $field.Box $null
    }
    $field
}

function Set-FieldSecret($Field, [string]$Value) {
    if ($Field.Toggle.IsChecked) { $Field.Box.Text = $Value } else { $Field.Secret.Password = $Value }
}

function Show-RoleNotice([string]$Role) {
    $tab = $tabs[$Role]
    $notes = @(Get-EnvProblems $tab.Document $Role | ForEach-Object { $_.Text })
    $notes += @($tab.Fields | Where-Object { $_.Problem } | ForEach-Object { $_.Problem })
    $ui["${Role}Notice"].Text = $notes -join "`n"
}

function Open-Role([string]$Role) {
    $tab = $tabs[$Role]
    $tab.Document = $null
    $tab.Fields = @()
    $panel = $ui["${Role}Fields"]
    $panel.Children.Clear()
    $panel.RowDefinitions.Clear()
    $path = Get-RoleFile $Role 'service.env'
    $exists = $path -and (Test-Path -LiteralPath $path -PathType Leaf)
    $ui["${Role}Path"].Text = "$path"
    $ui["${Role}Notice"].Text = ''
    $ui["${Role}Create"].Visibility = if ($path -and !$exists) { 'Visible' } else { 'Collapsed' }
    foreach ($name in 'Validate', 'Save', 'Reload') { $ui["${Role}$name"].Visibility = if ($exists) { 'Visible' } else { 'Collapsed' } }
    if (!$path) { $ui["${Role}Notice"].Text = 'The data directory is unknown. Correct service-config.cmd first.'; return }
    if (!$exists) { return }
    try {
        $document = Read-EnvDocument $path
        $tab.Fields = @(Get-EnvSchema $Role | ForEach-Object { New-Field $document $_ $panel })
        $tab.Document = $document
        Show-RoleNotice $Role
    } catch {
        foreach ($name in 'Validate', 'Save') { $ui["${Role}$name"].Visibility = 'Collapsed' }
        $ui["${Role}Notice"].Text = $_.Exception.Message
    }
}

function Update-Settings {
    # Pick up files that an action created. Never discard what the user is typing.
    if (!$values) { Open-General }
    foreach ($role in 'gateway', 'manager') { if (!$tabs[$role].Document) { Open-Role $role } }
}

function Update-RoleDocument([string]$Role) {
    $tab = $tabs[$Role]
    if (!$tab.Document) { throw 'Reload the settings first.' }
    foreach ($field in $tab.Fields) {
        if ($field.Kind -eq 'uuid') { continue }
        $stored = Get-EnvValue $tab.Document $field.Key
        if ($field.Kind -eq 'users') {
            [void]$field.Grid.CommitEdit('Cell', $true)
            [void]$field.Grid.CommitEdit('Row', $true)
            $rows = @(foreach ($row in $field.Table.Rows) {
                if ($row.RowState -ne 'Deleted' -and "$($row['sub'])$($row['sid'])".Trim()) {
                    [pscustomobject]@{ sub = "$($row['sub'])"; sid = "$($row['sid'])" }
                }
            })
            $text = ConvertTo-WindowsUsers $rows
            try { $before = ConvertTo-WindowsUsers @(ConvertFrom-WindowsUsers "$stored") } catch { $before = '[]' }
            if (![string]::Equals($text, $before, [StringComparison]::Ordinal)) { Set-EnvValue $tab.Document $field.Key $text }
            continue
        }
        if ($field.Masked) {
            if (!$field.Dirty) { continue }
            $value = if ($field.Toggle.IsChecked) { $field.Box.Text } else { $field.Secret.Password }
        } else { $value = $field.Box.Text }
        if ([string]::Equals($value, "$stored", [StringComparison]::Ordinal)) { continue }
        # The programs reject an empty number, so clearing it means using the default.
        if (!$value -and $field.Kind -eq 'number') { Remove-EnvValue $tab.Document $field.Key }
        else { Set-EnvValue $tab.Document $field.Key $value }
    }
}

function Test-Role([string]$Role) {
    Update-RoleDocument $Role
    Show-RoleNotice $Role
    $result = Test-EnvDocument $tabs[$Role].Document (Join-Path $root $programs[$Role])
    Add-Output $(if ($result.ExitCode) { "The $Role settings are not valid. $($result.Message)" } else { "The $Role settings are valid." })
    $result
}

function Save-Role([string]$Role) {
    $result = Test-Role $Role
    $entry = Get-RoleReport $Role
    $incomplete = $false
    if ($result.ExitCode) {
        # A service that is installed, or may be, must never find incomplete settings at its next start.
        if (!$entry -or $entry.status -ne 'Missing') { throw "The $Role settings were not saved. $($result.Message)" }
        if (!(Confirm-Choice "The settings are not complete. $($result.Message)`n`nThe $Role service is not installed. Save them as unfinished?")) { return }
        $incomplete = $true
    }
    $path = $tabs[$Role].Document.Path
    try { Save-EnvDocument $tabs[$Role].Document (Join-Path $root $programs[$Role]) -AllowIncomplete:$incomplete }
    catch {
        # The library reports a changed owner or access rule after the content is already in place.
        if ($_.Exception.Message -notlike 'The settings were saved, but*') { throw }
        Open-Role $Role
        Add-Output "[WARNING] $($_.Exception.Message)"
        Show-Notice $_.Exception.Message
        Start-Refresh
        return
    }
    Add-Output "Saved $path"
    Open-Role $Role
    if ($entry -and $entry.status -eq 'Running') {
        Show-Notice "Saved. The running $Role service keeps its old settings until you press Restart on the Status tab." 'Information'
    }
    Start-Refresh
}

# ---- logs ----

function Update-Log {
    $path = Get-RoleFile $ui.LogRole.SelectedItem.Content (Join-Path 'logs' $ui.LogFile.SelectedItem.Content)
    $ui.LogPath.Text = "$path"
    try {
        $text = if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) {
            (@(Get-FileTail $path 200) -join "`r`n") -replace '\x1b\[[0-9;]*m', ''
        } else { 'No log file yet.' }
    } catch { $text = $_.Exception.Message }
    if ($text -cne $ui.LogText.Text) {
        $ui.LogText.Text = $text
        $ui.LogText.ScrollToEnd()
    }
}

# ---- window ----

function New-MainWindow {
    $names = @{ gateway = 'Gateway'; manager = 'Manager' }
    $rows = foreach ($role in 'gateway', 'manager') { $roleRow.Replace('@ROLE@', $role) }
    $pages = foreach ($role in 'gateway', 'manager') { $roleTab.Replace('@ROLE@', $role).Replace('@TITLE@', $names[$role]) }
    $text = $xaml.Replace('@ROWS@', $rows -join '').Replace('@TABS@', $pages -join '')
    $ui.Window = [Windows.Markup.XamlReader]::Parse($text)
    foreach ($match in [regex]::Matches($text, 'x:Name="(\w+)"')) {
        $ui[$match.Groups[1].Value] = $ui.Window.FindName($match.Groups[1].Value)
    }
    $ui.Window.Width = [Math]::Min($ui.Window.Width, [Windows.SystemParameters]::WorkArea.Width)
    $ui.Window.Height = [Math]::Min($ui.Window.Height, [Windows.SystemParameters]::WorkArea.Height)
    $ui.ActionTimer = [Windows.Threading.DispatcherTimer]@{ Interval = [TimeSpan]::FromMilliseconds(200) }
    $ui.LogTimer = [Windows.Threading.DispatcherTimer]@{ Interval = [TimeSpan]::FromSeconds(2) }
    $ui.ActionTimer.Add_Tick({ Invoke-Safely { Update-Action } })
    $ui.LogTimer.Add_Tick({ Invoke-Safely { Update-Log } })

    $ui.Refresh.Add_Click({ Invoke-Safely { Start-Refresh } })
    $ui.SetUp.Add_Click({ Invoke-Safely { Start-SetUp } })
    $ui.GeneralSave.Add_Click({ Invoke-Safely { Save-General } })
    $ui.GeneralReload.Add_Click({ Invoke-Safely { Open-General; Update-Settings } })
    $ui.FirewallGatewayAdd.Add_Click({ Invoke-Safely { Add-FirewallRule 'gateway' } })
    $ui.FirewallGatewayRemove.Add_Click({ Invoke-Safely { Remove-FirewallRule 'gateway' } })
    $ui.FirewallManagerAdd.Add_Click({ Invoke-Safely { Add-FirewallRule 'manager' } })
    $ui.FirewallManagerRemove.Add_Click({ Invoke-Safely { Remove-FirewallRule 'manager' } })
    foreach ($button in $ui.Refresh, $ui.SetUp, $ui.GeneralSave, $ui.GeneralReload, $ui.FirewallGatewayAdd, $ui.FirewallGatewayRemove,
        $ui.FirewallManagerAdd, $ui.FirewallManagerRemove) { $buttons.Add($button) }
    foreach ($role in 'gateway', 'manager') {
        foreach ($action in 'Install', 'Start', 'Stop', 'Restart', 'Check') {
            $button = $ui["${role}$action"]
            $button.Tag = @{ Role = $role; Action = $action.ToLowerInvariant() }
            $button.Add_Click({ Invoke-Safely { Invoke-RoleAction $this.Tag.Role $this.Tag.Action } })
            $buttons.Add($button)
        }
        foreach ($name in 'Create', 'Validate', 'Save', 'Reload') {
            $ui["${role}$name"].Tag = $role
            $buttons.Add($ui["${role}$name"])
        }
        $ui["${role}Create"].Add_Click({ Invoke-Safely { Start-Action 'service-control.cmd' @('init', $this.Tag) { Start-Refresh } } })
        $ui["${role}Validate"].Add_Click({ Invoke-Safely { Test-Role $this.Tag } })
        $ui["${role}Save"].Add_Click({ Invoke-Safely { Save-Role $this.Tag } })
        $ui["${role}Reload"].Add_Click({ Invoke-Safely { Open-Role $this.Tag } })
    }
    $ui.LogRefresh.Add_Click({ Invoke-Safely { Update-Log } })
    $ui.LogRole.Add_SelectionChanged({ Invoke-Safely { Update-Log } })
    $ui.LogFile.Add_SelectionChanged({ Invoke-Safely { Update-Log } })
    $ui.LogFollow.Add_Checked({ Invoke-Safely { Update-Log; $ui.LogTimer.Start() } })
    $ui.LogFollow.Add_Unchecked({ Invoke-Safely { $ui.LogTimer.Stop() } })
    $ui.Window.Add_ContentRendered({ Invoke-Safely { Open-General; Update-Settings; Update-Log; Start-Refresh } })
    $ui.Window.Add_Closing({
        param($source, $closing)
        Invoke-Safely {
            if ($running -and !(Confirm-Choice "$($running.Label) is still running. Closing this window can interrupt it. Close anyway?")) {
                $closing.Cancel = $true
            }
        }
    })
}

function Assert-Ui($Condition, [string]$Text) { if (!$Condition) { throw "UI self-test failed. $Text" } }

function Invoke-SelfTest {
    # Build and fill every page without showing the window, elevating or starting a process.
    $source = [IO.File]::ReadAllText($PSCommandPath)
    foreach ($match in [regex]::Matches($source, '\$ui\.(\w+)')) {
        Assert-Ui $ui[$match.Groups[1].Value] "Missing control $($match.Groups[1].Value)"
    }
    foreach ($match in [regex]::Matches($source, '\$ui\["\$\{role\}(\w+)"\]', 'IgnoreCase')) {
        foreach ($role in 'gateway', 'manager') { Assert-Ui $ui["$role$($match.Groups[1].Value)"] "Missing control $role$($match.Groups[1].Value)" }
    }
    $folder = Join-Path ([IO.Path]::GetTempPath()) "streamio-ui-test-$([guid]::NewGuid())"
    try {
        # A site file from before the role settings existed.
        Show-General @{
            STREAMIO_DATA = $folder; GATEWAY_PORT = '8080'; SESSION_MANAGER_PORT = '9100'; STREAMIO_LOCAL_PORT = '8123'
            STREAMIO_CLIENTS = 'LocalSubnet'; STREAMIO_ROLES = ''; STREAMIO_DEPENDENCY_SERVICES = ''
        }
        Assert-Ui ($ui.RoleGateway.IsChecked -and $ui.RoleManager.IsChecked) 'An empty role list must select both roles'
        $ui.GatewayPort.Text = '8081'
        $changes = Get-GeneralChanges
        Assert-Ui ((@($changes.Keys | Sort-Object) -join ' ') -ceq 'GATEWAY_PORT STREAMIO_DEPENDENCY_SERVICES STREAMIO_ROLES') 'General changes'
        Assert-Ui ($changes['STREAMIO_ROLES'] -ceq 'gateway manager') 'Role list'

        Update-Settings
        Assert-Ui ($ui['gatewayCreate'].Visibility -eq 'Visible' -and $ui['gatewaySave'].Visibility -eq 'Collapsed') 'Page without a file'
        foreach ($role in 'gateway', 'manager') {
            [void](New-Item -ItemType Directory -Path (Join-Path $folder $role))
            $text = [IO.File]::ReadAllText((Join-Path $root "$role.env.example"))
            $text = $text.Replace('VDI_SECRET=', 'VDI_SECRET=sample-secret').Replace('WINDOWS_USERS=[]', 'WINDOWS_USERS=[{"sub":"one","sid":"S-1-5-21-1-2-3-1001"}]')
            [IO.File]::WriteAllText((Join-Path $folder "$role\service.env"), $text)
        }
        Update-Settings
        foreach ($role in 'gateway', 'manager') {
            $tab = $tabs[$role]
            Assert-Ui ($tab.Document -and $tab.Fields.Count -eq @(Get-EnvSchema $role).Count) "$role fields"
            $before = [Convert]::ToBase64String((ConvertTo-EnvBytes $tab.Document))
            Update-RoleDocument $role
            Assert-Ui ([Convert]::ToBase64String((ConvertTo-EnvBytes $tab.Document)) -ceq $before) "Untouched $role page changed the settings"
            $field = $tab.Fields | Where-Object { $_.Key -eq 'VDI_SECRET' }
            Assert-Ui (!$field.Secret.Password -and !$field.Box.Text -and !$field.Dirty) 'A stored secret reached the screen'
            $field.Toggle.IsChecked = $true
            Assert-Ui ($field.Box.Text -ceq 'sample-secret' -and !$field.Dirty) 'Show'
            $field.Toggle.IsChecked = $false
            Assert-Ui (!$field.Box.Text -and !$field.Secret.Password -and !$field.Dirty) 'Hide'
            Set-FieldSecret $field 'new-secret'
            $field.Toggle.IsChecked = $true
            Assert-Ui ($field.Dirty -and $field.Box.Text -ceq 'new-secret') 'Edited secret'
            Update-RoleDocument $role
            Assert-Ui ((Get-EnvValue $tab.Document 'VDI_SECRET') -ceq 'new-secret') 'Edited secret was not applied'
        }
        $users = $tabs.manager.Fields | Where-Object { $_.Key -eq 'WINDOWS_USERS' }
        [void]$users.Table.Rows.Add('two', 'S-1-5-21-1-2-3-1002')
        [void]$users.Table.Rows.Add($null, $null)
        Update-RoleDocument 'manager'
        $list = @(ConvertFrom-WindowsUsers (Get-EnvValue $tabs.manager.Document 'WINDOWS_USERS'))
        Assert-Ui ($list.Count -eq 2 -and $list[1].sub -ceq 'two') 'User list'
        $limit = $tabs.manager.Fields | Where-Object { $_.Key -eq 'MAX_SESSIONS' }
        $limit.Box.Text = '4'
        Update-RoleDocument 'manager'
        Assert-Ui ((Get-EnvValue $tabs.manager.Document 'MAX_SESSIONS') -ceq '4') 'Optional number'
        $limit.Box.Text = ''
        Update-RoleDocument 'manager'
        Assert-Ui ($null -eq (Get-EnvValue $tabs.manager.Document 'MAX_SESSIONS')) 'Cleared optional number'

        $sample = '{"version":1,"checks":[{"Id":"install-path","State":"ok","Text":"C:\\Streamio"}],"roles":[{"role":"gateway","service":"StreamioGateway",' +
            '"status":"Missing","port":8080,"config":"C:\\x","logs":"C:\\y","checks":[{"Id":"service","State":"fail","Text":"Missing"},{"Id":"firewall","State":"warn","Text":"No rule"}]}]}'
        # Exit code 1 with a report is the normal result on a new host.
        Show-Report @('[fail] gateway service', "STREAMIO-REPORT $sample") 1
        Assert-Ui ($report -and $ui.Checks.Items.Count -eq 3 -and !$ui.StatusNotice.Text) 'Report rows'
        Assert-Ui ($ui['gatewayState'].Text.Contains('Missing') -and $ui['managerState'].Text.Contains('not selected')) 'Role state'
        Assert-Ui ($ui.FirewallGatewayState.Text -ceq '[warn] No rule') 'Firewall state'
        foreach ($lines in @('[ERROR] Invalid port.'), @('STREAMIO-REPORT {broken'), @()) {
            Show-Report $lines 1
            Assert-Ui (!$report -and $ui.Checks.Items.Count -eq 1 -and $ui.StatusNotice.Text) 'Missing report'
        }
        Update-Log
        Assert-Ui ($ui.LogText.Text -ceq 'No log file yet.') 'Log page'
        foreach ($token in 'a b', 'a&b', '%PATH%', '"', "a`n") {
            $refused = $false
            try { Start-Action 'start-streamio.cmd' @($token) {} } catch { $refused = $_.Exception.Message -match 'argument' }
            Assert-Ui $refused 'An unsafe argument was accepted'
        }
    } finally { if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force } }
    Write-Host 'UI self-test OK'
}

try {
    $user = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$SelfTest -and !$user.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        # Without UAC, RunAs can return an ordinary process. Do not start another one forever.
        if ($Elevated) { throw 'Administrator rights are required.' }
        $line = '-NoLogo -NoProfile -STA -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File "{0}" -Elevated' -f $PSCommandPath
        Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -ArgumentList $line -Verb RunAs
        exit 0
    }
    Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
    . (Join-Path $root 'streamio-config.ps1')
    New-MainWindow
    if ($SelfTest) { Invoke-SelfTest } else { [void]$ui.Window.ShowDialog() }
    exit 0
} catch {
    $text = "Streamio setup could not continue. $($_.Exception.Message)`n`nstart-streamio.cmd offers the same setup without a window."
    if ($SelfTest) { Write-Host $text; Write-Host $_.ScriptStackTrace; exit 1 }
    # The console is hidden. Server Core has no WPF, so fall back to the script host.
    try {
        Add-Type -AssemblyName PresentationFramework
        [void][Windows.MessageBox]::Show($text, $title, 'OK', 'Error')
    } catch { [void](New-Object -ComObject WScript.Shell).Popup($text, 0, $title, 16) }
    exit 1
}
