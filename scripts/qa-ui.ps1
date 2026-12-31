# QA de interface do Lazuli por UI Automation (nao eleva, nao mexe em configuracoes do usuario alem de abrir/fechar paineis).
# Uso:  powershell -NoProfile -File scripts\qa-ui.ps1 -Exe <Lazuli.exe> -Mode map|walk [-Steps 200] [-Seed 1]
param(
    [Parameter(Mandatory)] [string] $Exe,
    [ValidateSet('map', 'walk')] [string] $Mode = 'map',
    [int] $Steps = 200,
    [int] $Seed = 1
)
Add-Type -AssemblyName UIAutomationClient; Add-Type -AssemblyName UIAutomationTypes; Add-Type -AssemblyName System.Drawing
$ae = [System.Windows.Automation.AutomationElement]; $desc = [System.Windows.Automation.TreeScope]::Descendants
$errLog = Join-Path $env:LOCALAPPDATA 'Lazuli\logs\error.log'
$errBefore = if (Test-Path $errLog) { (Get-Item $errLog).Length } else { 0 }

function Start-App {
    Get-Process Lazuli -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 1
    $env:LAZULI_NOUPDATE = '1'
    $dir = Split-Path $Exe -Parent
    $script:proc = Start-Process $Exe -WorkingDirectory $dir -PassThru
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 500
        $p = Get-Process Lazuli -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -eq 'Lazuli' } | Select-Object -First 1
        if ($p) { $script:proc = $p; Start-Sleep 2; return }
    }
    throw 'o app nao abriu'
}
function Root { $ae::FromHandle($script:proc.MainWindowHandle) }
function Names { (Root).FindAll($desc, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -Unique }
function Find([string]$name) { (Root).FindFirst($desc, (New-Object System.Windows.Automation.PropertyCondition($ae::NameProperty, $name))) }
function Click([string]$name) {
    $e = Find $name
    if (-not $e) { return $false }
    try { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); return $true } catch { return $false }
}
function Alive { $script:proc.Refresh(); -not $script:proc.HasExited }
function NewErrors { if (Test-Path $errLog) { (Get-Item $errLog).Length -gt $errBefore } else { $false } }

if ($Mode -eq 'map') {
    Start-App
    "== inicial"; (Names) -join ' | '
    foreach ($b in 'Home', 'Script Hub', 'Auto-execute', 'Scripts', 'Output', 'Settings') {
        $ok = Click $b; Start-Sleep -Milliseconds 700
        "== apos clicar '$b' (achou botao: $ok)"; (Names) -join ' | '
    }
    Get-Process Lazuli -ErrorAction SilentlyContinue | Stop-Process -Force
}

if ($Mode -eq 'walk') {
    Start-App
    $rng = New-Object System.Random($Seed)
    $log = New-Object System.Collections.Generic.List[string]
    $violations = New-Object System.Collections.Generic.List[string]
    function State {
        $n = Names
        [pscustomobject]@{
            Home     = [bool]($n -contains 'Open Roblox')
            Hub      = [bool]($n -contains 'Powered by ScriptBlox.com')
            Auto     = [bool]($n -contains 'Options')
            Settings = [bool](($n -contains 'Restore defaults') -or ($n -contains 'Theme') -or ($n -contains 'Back to editor') -or ($n -contains 'Done'))
            Console  = [bool]($n | Where-Object { $_ -match '^Warnings \d+' })
            Library  = [bool]($n -contains 'Reload scripts')
        }
    }
    $simple = $env:LAZULI_LAYOUT -eq 'simple'
    $pages = @{ 'Home' = 'Home'; 'Script Hub' = 'Hub'; 'Auto-execute' = 'Auto' }
    $actions = @('Home', 'Script Hub', 'Auto-execute', 'Editor', 'Scripts', 'Output', 'Settings', 'Roblox clients', 'Back to editor', 'Appearance', 'Interface', 'Lazuli', 'About', 'Settings', 'Output', 'Home', 'Script Hub', 'Main', 'Script 1', 'Latest', 'Trending', 'Popular', 'Add script')
    if ($simple) { $actions = @('Settings', 'Done', 'Output', 'Main', 'Script 1', 'Settings', 'Output', 'Manage', 'OK', 'Cancel', 'Execute', 'Kill Roblox', 'Done', 'Main') }
    for ($i = 1; $i -le $Steps; $i++) {
        if (-not (Alive)) { $violations.Add("[passo $i] o app FECHOU/TRAVOU"); break }
        $act = $actions[$rng.Next($actions.Count)]
        $before = State
        if (-not (Click $act)) { $log.Add("$i. $act (botao ausente)"); continue }
        Start-Sleep -Milliseconds 350
        $after = State
        $log.Add("$i. $act -> Home=$($after.Home) Hub=$($after.Hub) Auto=$($after.Auto) Settings=$($after.Settings) Console=$($after.Console) Library=$($after.Library)")
        $ctx = "[passo $i apos '$act'] "
        # R1: com Settings aberta nenhuma pagina de baixo pode aparecer por tras
        if ($after.Settings -and ($after.Home -or $after.Hub -or $after.Auto)) { $violations.Add($ctx + 'pagina de baixo visivel com as Settings abertas') }
        # R2: no maximo uma pagina (Home/Hub/Auto) por vez
        if ((@($after.Home, $after.Hub, $after.Auto) | Where-Object { $_ }).Count -gt 1) { $violations.Add($ctx + 'mais de uma pagina visivel ao mesmo tempo') }
        # R3: botoes de pagina levam a ela e fecham as Settings
        if ($pages.ContainsKey($act)) {
            if (-not $after.($pages[$act])) { $violations.Add($ctx + "a pagina '$act' nao apareceu") }
            if ($after.Settings) { $violations.Add($ctx + "o botao '$act' nao fechou as Settings (parece morto)") }
        }
        if (($act -eq 'Main' -or $act -eq 'Script 1') -and ($after.Settings -or $after.Home -or $after.Hub -or $after.Auto)) { $violations.Add($ctx + 'trocar de aba nao mostrou o editor') }
        if ($act -eq 'Editor' -and ($after.Settings -or $after.Home -or $after.Hub -or $after.Auto)) { $violations.Add($ctx + 'o botao Editor nao mostrou o editor limpo') }
        # R4: Output e Settings alternam
        if ($act -eq 'Output' -and $after.Console -eq $before.Console) { $violations.Add($ctx + 'Output nao alternou') }
        if ($act -eq 'Settings' -and $after.Settings -eq $before.Settings) { $violations.Add($ctx + 'Settings nao alternou') }
        if ($act -eq 'Done' -and $before.Settings -and $after.Settings) { $violations.Add($ctx + "'Done' nao fechou as Settings") }
        if ($simple -and ($act -eq 'Main' -or $act -eq 'Script 1') -and $after.Settings) { $violations.Add($ctx + 'trocar de aba nao fechou as Settings (simples)') }
        if ($act -eq 'Back to editor' -and $before.Settings -and $after.Settings) { $violations.Add($ctx + "'Back to editor' nao fechou as Settings") }
        if (NewErrors) { $violations.Add($ctx + 'novo registro em error.log'); break }
    }
    "== passos executados: $($log.Count)"
    $log | Select-Object -Last 12
    "== VIOLACOES: $($violations.Count)"
    $violations | Group-Object { $_ -replace '^\[passo \d+ apos ''([^'']+)''\] ', '$1: ' } | ForEach-Object { "{0,3}x  {1}   (1o: {2})" -f $_.Count, $_.Name, ($_.Group[0] -replace '\].*', ']') }
    Get-Process Lazuli -ErrorAction SilentlyContinue | Stop-Process -Force
}
