# Values shared by the driver packaging, take-card and give-card scripts.
# Adapted from winawdl's scripts\driver-settings.ps1 for Intel AX201 cards.
$repoRoot = Split-Path $PSScriptRoot -Parent

$DriverSettings = @{
  InfName      = 'winawdl_regproxy.inf'
  BuildDir     = "$repoRoot\driver\regproxy\build"
  PackageDir   = "$repoRoot\driver\regproxy\build\package"
  PackageFiles = @('winawdl_regproxy.inf', 'winawdl_regproxy.dll')
  CertSubject  = 'CN=winairdrop driver signing (local test)'
  CertFile     = 'winairdrop-signing.cer'
  # The cards the radio drives (iwxradio/src/cards.h): Qu/QuZ CNVi, AX200,
  # AX210 family, the Bz AX203, experimental BE200/BE201 and the Ma AX211.
  DeviceIds    = @('43F0', 'A0F0', '02F0', '06F0', '34F0', '3DF0', '4DF0', '2723', '2725', '272B', '7A70', '7AF0', '51F0', '51F1', '54F0', '7F70', '7740', 'A840', '7E40')
  TrustStores  = @('Root', 'TrustedPublisher')
}

# The WinUSB package for the USB adapters the radio drives over libusb. No
# custom DLL: the INF binds the system WinUSB, so only the INF is staged and
# only the catalog is signed. It shares the register proxy's signing cert and
# trust stores.
$WinUsbSettings = @{
  InfName      = 'nekodrop_winusb.inf'
  SourceDir    = "$repoRoot\driver\winusb"
  PackageDir   = "$repoRoot\driver\winusb\build\package"
  PackageFiles = @('nekodrop_winusb.inf')
  CertSubject  = $DriverSettings.CertSubject
  CertFile     = $DriverSettings.CertFile
  # 'vendor:device' USB IDs the INF matches (TP-Link RTL8832CU, C8852C die).
  UsbIds       = @('2357:0150')
  TrustStores  = $DriverSettings.TrustStores
}

function Get-PublishedPackages {
  $store = [xml](pnputil /enum-drivers /format xml | Out-String)
  $store.PnpUtil.Driver |
    Where-Object { $_.OriginalName -eq $DriverSettings.InfName -and
                   $_.ProviderName -eq 'winairdrop project' } |
    ForEach-Object { $_.DriverName }
}

function Get-PublishedWinUsbPackages {
  $store = [xml](pnputil /enum-drivers /format xml | Out-String)
  $store.PnpUtil.Driver |
    Where-Object { $_.OriginalName -eq $WinUsbSettings.InfName -and
                   $_.ProviderName -eq 'winairdrop project' } |
    ForEach-Object { $_.DriverName }
}

function Get-WifiCard {
  Get-PnpDevice -PresentOnly |
    Where-Object {
      $id = $_.InstanceId
      $name = $_.FriendlyName
      $id -like 'PCI\VEN_8086&DEV_*' -and
        ($DriverSettings.DeviceIds | Where-Object {
          if ($_ -eq 'A840') { $id -match '^PCI\\VEN_8086&DEV_A840(?=&|\\|$)' -and $name -notmatch '\bBE211\b' }
          else { $id -like "PCI\VEN_8086&DEV_$_*" }
        })
    } |
    Select-Object -First 1
}

# The USB adapter the radio drives over WinUSB, by its generic VID/PID with a
# 4-hex boundary (a 5-digit PID can never match).
function Get-WinUsbCard {
  $pattern = '^USB\\(?:' + (($WinUsbSettings.UsbIds | ForEach-Object {
                $v, $d = $_ -split ':'; "VID_$v&PID_$d" }) -join '|') + ')(?=&|\\|$)'
  Get-PnpDevice -PresentOnly |
    Where-Object { $_.InstanceId -match $pattern } |
    Select-Object -First 1
}

function Get-WifiCardHardwareId {
  $card = Get-WifiCard
  if (-not $card) { return $null }
  # The generic ID the INF matches, e.g. PCI\VEN_8086&DEV_43F0.
  ($card.InstanceId -split '&SUBSYS')[0]
}

function Get-WinUsbCardHardwareId {
  $card = Get-WinUsbCard
  if (-not $card) { return $null }
  # The generic ID the INF matches: USB\VID_2357&PID_0150 (no REV/interface).
  if ($card.InstanceId -match '^USB\\VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})') {
    return ("USB\VID_$($Matches[1])&PID_$($Matches[2])").ToUpper()
  }
  return $null
}

function Show-WifiCardDriver {
  $card = Get-WifiCard
  if (-not $card) { 'No supported Intel Wi-Fi card found.'; return }
  $service = (Get-PnpDeviceProperty -InstanceId $card.InstanceId `
                -KeyName DEVPKEY_Device_Service).Data
  $inf = (Get-PnpDeviceProperty -InstanceId $card.InstanceId `
            -KeyName DEVPKEY_Device_DriverInfPath).Data
  "Wi-Fi card: $($card.FriendlyName)"
  "  status $($card.Status), problem code $($card.ConfigManagerErrorCode)"
  "  service $service, driver package $inf"
}

function Show-WinUsbCardDriver {
  $card = Get-WinUsbCard
  if (-not $card) { 'No supported USB Wi-Fi adapter found.'; return }
  $service = (Get-PnpDeviceProperty -InstanceId $card.InstanceId `
                -KeyName DEVPKEY_Device_Service).Data
  $inf = (Get-PnpDeviceProperty -InstanceId $card.InstanceId `
            -KeyName DEVPKEY_Device_DriverInfPath).Data
  "USB Wi-Fi adapter: $($card.FriendlyName)"
  "  status $($card.Status), problem code $($card.ConfigManagerErrorCode)"
  "  service $service, driver package $inf"
}

# True when some network other than the Wi-Fi card is up, so taking the card
# does not cut this PC off.
function Test-OtherNetwork {
  $cardIds = @(@(Get-WifiCard) + @(Get-WinUsbCard) | Where-Object { $_ } |
               ForEach-Object { $_.InstanceId })
  $others = Get-NetAdapter -Physical -ErrorAction SilentlyContinue |
    Where-Object { $_.Status -eq 'Up' -and $_.PnPDeviceID -notin $cardIds }
  [bool]$others
}
