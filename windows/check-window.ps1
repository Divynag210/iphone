# Opens the real Ferry.exe with a pretend iPhone, copies photos by pressing its buttons, and
# takes pictures. The screen must not be locked, because Windows draws nothing then.
# Usage: windows/check-window.ps1 <Ferry.exe> <ferry-probe.exe> <folder for the pictures>
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Probe, [Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Win {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr target, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Box box);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
  public struct Box { public int Left, Top, Right, Bottom; }
}
'@
[Win]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
$Exe, $Probe = (Resolve-Path $Exe, $Probe).Path
$Out = (New-Item -ItemType Directory -Force $Out).FullName
$work = (New-Item -ItemType Directory "$env:TEMP\ferry-window-$PID").FullName
$env:FERRY_HOME = $work
$script:problems = 0

function Test-That([string]$what, [bool]$ok, [string]$detail = '') {
  if (-not $ok) { $script:problems++ }
  "$(if ($ok) { 'PASS' } else { 'FAIL' })  $what$(if ($detail) { "  ($detail)" })"
}
function Wait-For([scriptblock]$condition, [int]$seconds = 30) {
  for ($i = 0; $i -lt $seconds * 5; $i++) { if (& $condition) { return $true }; Start-Sleep -Milliseconds 200 }
  return $false
}
function Find-Item([string]$name) {
  $window.FindFirst('Descendants', (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $name))
}
function Open-Ferry([string]$theme) {
  $env:FERRY_THEME = $theme
  $app = Start-Process $Exe -PassThru
  Wait-For { $app.Refresh(); $app.MainWindowHandle -ne 0 } | Out-Null
  [Win]::SetWindowPos($app.MainWindowHandle, [IntPtr]::Zero, 0, 0, 1080, 780, 0x0010) | Out-Null
  # While a window is starting, Windows hands out a stand-in that stays empty for good.
  Wait-For { $script:window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle); $window.Current.ClassName -eq 'Window' } | Out-Null
  $app
}
function Save-Picture([Diagnostics.Process]$app, [string]$name) {
  $box = New-Object Win+Box
  [Win]::GetWindowRect($app.MainWindowHandle, [ref]$box) | Out-Null
  $picture = New-Object Drawing.Bitmap ($box.Right - $box.Left), ($box.Bottom - $box.Top)
  $canvas = [Drawing.Graphics]::FromImage($picture)
  $target = $canvas.GetHdc()
  [Win]::PrintWindow($app.MainWindowHandle, $target, 2) | Out-Null
  $canvas.ReleaseHdc($target)
  $picture.Save("$Out\$name.png")
  $colours = @{}
  for ($x = 5; $x -lt $picture.Width; $x += 15) { for ($y = 5; $y -lt $picture.Height; $y += 15) { $colours[$picture.GetPixel($x, $y).ToArgb()] = 1 } }
  $canvas.Dispose(); $picture.Dispose()
  Test-That "draws $name" ($colours.Count -gt 100) "$($colours.Count) colours"
}

$demo = Start-Process $Probe -ArgumentList 'demo --allow-ms 5000 --ask-ms 4000 --pause-ms 40 --photo-bytes 6000000' -RedirectStandardOutput "$work\demo.txt" -WindowStyle Hidden -PassThru
$app = $null
try {
  Wait-For { $demo.HasExited -or (Get-Content "$work\demo.txt" -ErrorAction SilentlyContinue) } | Out-Null
  if ($demo.HasExited) { throw 'The pretend iPhone did not start. ferry-probe.exe needs the .NET 10 runtime.' }
  $env:FERRY_USBMUX = (Get-Content "$work\demo.txt" -TotalCount 1).Split('=')[1]
  New-Item -ItemType Directory "$work\copies" | Out-Null
  @{ Destination = "$work\copies"; Jpeg = $false; Motion = $false; ToPhotos = $true } | ConvertTo-Json | Out-File "$work\settings.json" -Encoding ascii

  $app = Open-Ferry 'light'
  Test-That 'shows the pairing code' (Wait-For { Find-Item 'Compare the codes' })
  Save-Picture $app 'pc-1-pairing'

  $toggles = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::IsTogglePatternAvailableProperty), $true
  function Get-Photos { @($window.FindAll('Descendants', $toggles) | Where-Object { $_.Current.Name -match '^(Photo|Video), ' }) }
  $hint = 'Look at your iPhone and allow Ferry to see your photos.'
  Test-That 'points to the question on the iPhone' (Wait-For { (Find-Item $hint) -and (Get-Photos).Count -eq 0 } 8)
  Test-That 'shows the photos' (Wait-For { (Get-Photos).Count -gt 10 })
  Test-That 'drops the hint after the answer' (Wait-For { -not (Find-Item $hint) } 3)
  Start-Sleep 2
  $photos = Get-Photos
  foreach ($i in 0, 1, 3, 4, 8, 9) { $photos[$i].GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() }
  Start-Sleep -Milliseconds 300
  Save-Picture $app 'pc-2-photos'
  (Find-Item 'Copy to this PC').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
  Start-Sleep 3
  Save-Picture $app 'pc-3-copying'
  $done = Wait-For { @(Get-ChildItem "$work\copies" -File | Where-Object Extension -ne '.ferrypart').Count -eq 6 }
  Test-That 'copies the chosen photos' $done "$(@(Get-ChildItem "$work\copies" -File).Count) files"
  Stop-Process -Id $app.Id -Force

  $app = Open-Ferry 'dark'
  Test-That 'connects again without a code' (Wait-For { (Get-Photos).Count -gt 10 } 8)
  Start-Sleep 2
  Save-Picture $app 'pc-4-dark'
}
finally {
  if ($app -and -not $app.HasExited) { Stop-Process -Id $app.Id -Force }
  Stop-Process -Id $demo.Id -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 500
  Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
if ($script:problems) { "$($script:problems) check(s) failed."; exit 1 }
'All checks passed.'
