#Requires -RunAsAdministrator
# Removes the Windows service and firewall rule. The app folder and its data are kept.
$name = 'BackupManager'
if (Get-Service $name -ErrorAction SilentlyContinue) {
    Stop-Service $name -Force
    sc.exe delete $name | Out-Null
}
Remove-NetFirewallRule -DisplayName 'Backup Manager' -ErrorAction SilentlyContinue
Write-Host "Service removed. Delete the install folder yourself if you no longer need the backups."
