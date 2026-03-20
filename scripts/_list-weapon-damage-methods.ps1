$dll = 'D:\SteamLibrary\steamapps\common\Outward\Outward_Data\Managed\Assembly-CSharp.dll'
if (-not (Test-Path $dll)) { $dll = 'C:\Games\Outward\Outward_Data\Managed\Assembly-CSharp.dll' }
if (-not (Test-Path $dll)) { Write-Error "Assembly-CSharp not found"; exit 1 }

$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path $dll).Path)
$wd = $asm.GetType('WeaponDamage')
$bf = [Reflection.BindingFlags]'Public,NonPublic,Static,Instance'
Write-Host '=== BuildDamage overloads ==='
$wd.GetMethods($bf) | Where-Object { $_.Name -eq 'BuildDamage' } | ForEach-Object { $_.ToString() }
Write-Host "`n=== Methods containing Damage in name (WeaponDamage) ==="
$wd.GetMethods($bf) | Where-Object { $_.Name -match 'Damage' } | ForEach-Object { $_.ToString() }
