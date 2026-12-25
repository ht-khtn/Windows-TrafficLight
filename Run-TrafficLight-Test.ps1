$exe = (Resolve-Path ".\bin\Release\net10.0-windows\TrafficLight.exe").Path

# Không cho chạy song song với bản gốc hoặc một instance khác.
$running = @(Get-CimInstance Win32_Process -Filter "Name='TrafficLight.exe'")
if ($running.Count -gt 0) {
    $running | Select-Object ProcessId, ExecutablePath | Format-Table
    throw "Hãy thoát hoàn toàn mọi instance TrafficLight trước khi test."
}

$settingsPath = "HKCU:\Software\WindowsTrafficLight"
$runPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$runName = "WindowsTrafficLight"

# Lưu trạng thái registry trước khi chạy.
$settingsExisted = Test-Path $settingsPath
$settings = if ($settingsExisted) { Get-ItemProperty $settingsPath } else { $null }
$run = Get-ItemProperty $runPath -ErrorAction SilentlyContinue

$hadOptOut = $settings -and ($settings.PSObject.Properties.Name -contains "StartupOptOut")
$hadEnabled = $settings -and ($settings.PSObject.Properties.Name -contains "Enabled")
$hadRun = $run -and ($run.PSObject.Properties.Name -contains $runName)

$oldOptOut = if ($hadOptOut) { $settings.StartupOptOut } else { $null }
$oldEnabled = if ($hadEnabled) { $settings.Enabled } else { $null }
$oldRun = if ($hadRun) { $run.$runName } else { $null }

try {
    # Ngăn bản development tự thay đường dẫn Startup của bản cài đặt.
    New-Item -Path $settingsPath -Force | Out-Null
    New-ItemProperty -Path $settingsPath -Name "StartupOptOut" `
        -Value 1 -PropertyType DWord -Force | Out-Null

    Write-Host "Starting fork: $exe" -ForegroundColor Cyan
    $p = Start-Process -FilePath $exe -PassThru

    Write-Host "Fork is running. Test it, then choose Exit from its tray menu." -ForegroundColor Green
    Wait-Process -Id $p.Id
}
finally {
    # Khôi phục đúng các giá trị trước khi test.
    if ($hadRun) {
        Set-ItemProperty -Path $runPath -Name $runName -Value $oldRun
    } else {
        Remove-ItemProperty -Path $runPath -Name $runName -ErrorAction SilentlyContinue
    }

    if ($hadOptOut) {
        Set-ItemProperty -Path $settingsPath -Name "StartupOptOut" -Value $oldOptOut
    } else {
        Remove-ItemProperty -Path $settingsPath -Name "StartupOptOut" -ErrorAction SilentlyContinue
    }

    if ($hadEnabled) {
        Set-ItemProperty -Path $settingsPath -Name "Enabled" -Value $oldEnabled
    } else {
        Remove-ItemProperty -Path $settingsPath -Name "Enabled" -ErrorAction SilentlyContinue
    }

    if (-not $settingsExisted) {
        Remove-Item $settingsPath -Force -ErrorAction SilentlyContinue
    }

    Write-Host "Previous registry settings restored." -ForegroundColor Green
}