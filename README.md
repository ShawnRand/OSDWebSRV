# OSD Web Service

An ASP.NET Core 8 web API that runs on **Windows Server 2022 / IIS** and provides two functions for ConfigMgr OSD task sequences running in WinPE:

| Endpoint | Purpose |
|---|---|
| `POST /api/logs/upload` | Accept a `.zip` of OSD/SMSTS logs from a WinPE TS step |
| `GET  /api/driverpackages` | Return all MECM driver packages (queried via WMI from the SMS Provider) |

All traffic is **HTTPS-only**. Every request (except `/health`) requires the `X-API-Key` header.

---

## Repository layout

```
OSD-Webservice/
├── Controllers/
│   ├── LogsController.cs           – POST /api/logs/upload
│   └── DriverPackagesController.cs – GET  /api/driverpackages
│                                     POST /api/driverpackages/refresh
├── Middleware/
│   └── ApiKeyMiddleware.cs         – API-key gate (constant-time compare)
├── Models/
│   ├── DriverPackage.cs
│   └── UploadResult.cs
├── Services/
│   ├── LogStorageService.cs        – writes zip + metadata under BasePath
│   └── MecmQueryService.cs         – WMI query to SMS Provider, 10-min cache
├── Program.cs
├── appsettings.json                – edit before deploying
├── web.config                      – IIS hosting + request-size limits
├── scripts/
│   ├── Submit-OSDLogs.ps1          – WinPE PS5.1 uploader
│   └── Get-DriverPackages.ps1      – WinPE PS5.1 package query
└── install/
    └── Install-OsdWebService.ps1   – IIS setup automation
```

---

## Prerequisites

| Component | Minimum version |
|---|---|
| Windows Server | 2022 |
| IIS | 10 (included with Windows Server) |
| [.NET 8 Hosting Bundle](https://dotnet.microsoft.com/download/dotnet/8.0) | 8.0.x |
| [IIS URL Rewrite Module](https://www.iis.net/downloads/microsoft/url-rewrite) | 2.1 |
| TLS certificate | issued by your internal CA, bound to the IIS server FQDN |

---

## Build & publish

```powershell
cd C:\temp\OSD-Webservice
dotnet publish -c Release -o C:\inetpub\OsdWebService
```

---

## Configuration (`appsettings.json`)

Edit `C:\inetpub\OsdWebService\appsettings.json` **before starting the service**:

```json
{
  "ApiKey": "REPLACE-WITH-A-STRONG-RANDOM-KEY",
  "LogStorage": {
    "BasePath": "C:\\OSDLogs"
  },
  "Mecm": {
    "SiteServer": "cm01.corp.contoso.com",
    "SiteCode":   "PS1"
  }
}
```

**Generate a strong API key:**
```powershell
[System.Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
```

---

## IIS installation

Run as a local administrator on the IIS server:

```powershell
.\install\Install-OsdWebService.ps1 `
    -PublishPath           C:\inetpub\OsdWebService `
    -CertificateThumbprint 'AB12CD34EF56...' `
    -LogStoragePath        C:\OSDLogs `
    -AppPoolIdentity       'CORP\svc-osdweb'
    # Script will prompt securely for the password
```

### Application pool identity requirements

The app pool identity needs:

1. **NTFS Modify** on `LogStorage:BasePath` (created by the install script).
2. **SMS Admins** local group membership on the MECM site server — required for WMI access to `ROOT\SMS\site_<code>`.

If the IIS server **is** the MECM site server you can use `NetworkService`; otherwise supply a domain service account.

---

## Stored log folder structure

```
C:\OSDLogs\
└── 2025\
    └── 07\
        └── DESKTOP-ABC123\
            ├── 20250714_103045_OSDLogs_DESKTOP-ABC123_20250714_103042.zip
            └── 20250714_103045_metadata.txt
```

The `metadata.txt` sidecar contains computer name, task sequence name, upload timestamp, and file size so MECM admins can triage without unzipping.

---

## WinPE client scripts

Both scripts require only **PowerShell 5.1** and `System.Net.Http` (present in all WinPE 10/11 images once the `WinPE-WMI` and `WinPE-PowerShell` optional components are added).

### Submit-OSDLogs.ps1 — task sequence step

Add a **Run PowerShell Script** step near the end of your TS (or in the error handler group):

```powershell
.\Submit-OSDLogs.ps1 `
    -ServiceBaseUrl "https://cm01-iis.corp.contoso.com" `
    -ApiKey         "your-api-key-here"
```

The script automatically reads `OSDComputerName` and `_SMSTSPackageName` from the TS environment.

### Get-DriverPackages.ps1 — driver selection

```powershell
# Find the right HP driver package for this model
$pkgs = .\Get-DriverPackages.ps1 `
            -ServiceBaseUrl      "https://cm01-iis.corp.contoso.com" `
            -ApiKey              "your-api-key-here" `
            -FilterByManufacturer "HP"

$model   = (Get-WmiObject Win32_ComputerSystem).Model
$match   = $pkgs | Where-Object { $_.name -like "*$model*" } | Select-Object -First 1

if ($match) {
    $tsEnv = New-Object -ComObject Microsoft.SMS.TSEnvironment
    $tsEnv.Value('OSDDriverPackageID') = $match.packageId
}
```

### Self-signed certificates in a lab

Add `-SkipCertificateValidation` to either script. **Never use this in production.**

---

## API reference

### `POST /api/logs/upload`

| Item | Detail |
|---|---|
| Content-Type | `multipart/form-data` |
| `file` | `.zip` attachment (required) |
| `computerName` | OSD machine name (required) |
| `taskSequenceName` | friendly TS name (optional) |
| Max body size | 500 MB |

Response (200):
```json
{ "success": true, "message": "Log file stored successfully.", "relativePath": "2025\\07\\DESKTOP-ABC123\\20250714_103045_OSDLogs.zip" }
```

### `GET /api/driverpackages`

Returns a JSON array. Results cached for 10 minutes.

```json
[
  {
    "packageId":    "PS100042",
    "name":         "HP EliteBook 840 G10 - Win11 23H2",
    "version":      "1.0",
    "description":  "",
    "manufacturer": "HP",
    "sourceSizeKb": 524288
  }
]
```

### `POST /api/driverpackages/refresh`

Clears the in-memory cache. Call this after importing new driver packages into MECM without waiting 10 minutes.

### `GET /health`

No API key required. Returns `200 Healthy` when the service is running.

---

## Troubleshooting

| Symptom | Check |
|---|---|
| 401 Unauthorized | Verify the `X-API-Key` header value matches `ApiKey` in appsettings.json |
| 500 on `/api/driverpackages` | Check IIS stdout log in `C:\inetpub\OsdWebService\logs\`. The app pool identity may lack SMS Admins membership. |
| Upload succeeds but file not found | Check `LogStorage:BasePath` NTFS permissions for the app pool identity. |
| WinPE cannot reach HTTPS endpoint | Ensure WinPE image includes `WinPE-WMI` and `WinPE-PowerShell`. Verify TLS cert is trusted (or use `-SkipCertificateValidation` in a lab). |
| `Compress-Archive` missing in WinPE | The script falls back to `System.IO.Compression.FileSystem` automatically. |
