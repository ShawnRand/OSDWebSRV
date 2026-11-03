# OSD Web Service

An ASP.NET Core 8 web API that runs on **Windows Server 2022 / IIS** and provides two functions for ConfigMgr OSD task sequences running in WinPE:

| Endpoint | Purpose |
|---|---|
| `POST /api/logs/upload` | Accept a `.zip` of OSD/SMSTS logs from a WinPE TS step |
| `GET  /api/driverpackages` | Return all MECM driver packages (queried via WMI from the SMS Provider) |

All traffic is **HTTPS-only**. Every request (except `/health`) requires the `X-API-Key` header.
The default HTTPS port is **8443**, leaving port 443 available for MECM roles.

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
| [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) | 8.0.x, Windows x64; required on the machine running `dotnet publish` |
| [.NET 8 Hosting Bundle](https://dotnet.microsoft.com/download/dotnet/8.0) | 8.0.x |
| [IIS URL Rewrite Module](https://www.iis.net/downloads/microsoft/url-rewrite) | 2.1 |
| TLS certificate | issued by your internal CA, bound to the IIS server FQDN |

The **SDK** builds and publishes the application. The **Hosting Bundle** lets IIS
run it and does not include the SDK. Install both when building directly on the
IIS server.

---

## Step-by-step server installation

These steps describe a **first installation**, building directly on the IIS server.
Run them in order. Replace the example server names, site code, service account,
and certificate thumbprint with your own values.

### 1. Prepare IIS and install the required tools

On the Windows Server, open **PowerShell as Administrator** and install IIS:

```powershell
Install-WindowsFeature Web-Server -IncludeManagementTools
```

Then install:

1. The **.NET 8 SDK, Windows x64**, from the download link above.
2. The **.NET 8 Hosting Bundle**, after IIS is installed. If you installed the
   Hosting Bundle before IIS, run its installer again and repair it.
3. **IIS URL Rewrite Module 2.1**. The installation script only warns if this is
   missing; it does not install the module.

Use the built-in **Windows PowerShell 5.1** for the IIS installation script.
PowerShell 7 is not required.

Complete any restart requested by the installers, then open a new elevated
PowerShell window so it picks up the updated PATH.

### 2. Verify the SDK is installed

Run this **before attempting to publish**:

```powershell
dotnet --list-sdks
dotnet --list-runtimes
```

The SDK list should include an `8.0.xxx` entry. The runtime list should include
`Microsoft.NETCore.App 8.0.x` and `Microsoft.AspNetCore.App 8.0.x`.
If the SDK list is empty, install the **SDK**, not just the Hosting Bundle.

### 3. Copy the source code and publish

Copy or clone this repository to `C:\temp\OSD-Webservice` on the server. Confirm
that this folder contains `OsdWebService.csproj`, `Program.cs`, and the `install`
folder.

**Run `dotnet publish` now: after installing the SDK, but before editing the
published configuration or running the IIS installation script.**

```powershell
cd C:\temp\OSD-Webservice
dotnet publish -c Release -o C:\inetpub\OsdWebService
```

Wait for the command to finish successfully. It builds the application and writes
the deployable files to `C:\inetpub\OsdWebService`. Confirm that this output folder
contains `OsdWebService.dll`, `web.config`, and `appsettings.json`.

Do not continue if publishing fails. If the error says the command could not be
loaded or no SDKs were found, return to step 2.

**Alternative: build on another Windows machine.** Install the .NET 8 SDK there,
run `dotnet publish -c Release -o C:\temp\OsdWebService-publish` from the source
folder, and copy the **entire contents** of that output folder to
`C:\inetpub\OsdWebService` on the server. Also copy the repository's `install`
folder to `C:\temp\OSD-Webservice\install` on the server for step 6.
The IIS server still needs the Hosting Bundle, but does not need the SDK in this
alternative.

### 4. Generate the API key and configure the published application

Edit `C:\inetpub\OsdWebService\appsettings.json` **after publishing and before
creating the IIS website**. Update the following settings, leaving other existing
settings in place:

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

**Generate a strong API key (Windows PowerShell 5.1 and PowerShell 7):**
```powershell
$bytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
try {
    $rng.GetBytes($bytes)
    [System.Convert]::ToBase64String($bytes)
}
finally {
    $rng.Dispose()
}
```

This generates a 32-byte cryptographically secure random key encoded as Base64.
Copy the **entire output, including the trailing `=`**, into the `ApiKey` setting
and keep it secret. Use this exact same key in the client scripts. The static
`RandomNumberGenerator.GetBytes(32)` shorthand requires newer .NET APIs and is
not available in Windows PowerShell 5.1.

Set `Mecm:SiteServer` to your MECM SMS Provider server FQDN and `Mecm:SiteCode` to
your three-character site code. Keep `LogStorage:BasePath` consistent with the
`-LogStoragePath` value used in step 6. Save the file.

### 5. Prepare the certificate and application pool account

Import your server TLS certificate, including its private key, into
**Certificates (Local Computer) > Personal > Certificates**. Its name must match
the FQDN clients will use, and clients must trust its issuing CA.

List the installed certificates to find the thumbprint:

```powershell
Get-ChildItem Cert:\LocalMachine\My | Format-Table Subject, Thumbprint
```

The application pool identity needs:

1. **NTFS Modify** on `LogStorage:BasePath` (granted by the install script).
2. **SMS Admins** local group membership on the MECM site server for WMI access
   to `ROOT\SMS\site_<code>`.

If the IIS server **is** the MECM site server you can use `NetworkService` by
omitting `-AppPoolIdentity` in step 6. Otherwise, prepare a domain service account
and grant it the MECM access above.

Ensure DNS resolves your service FQDN to the IIS server and your firewall permits
inbound TCP 8443 from the required clients. The script creates a port-wide HTTPS
binding; confirm that port 8443 is available and does not conflict with an existing
IIS website. Leave any existing MECM HTTPS binding on port 443 unchanged.

### 6. Run the IIS installation script

Open **Windows PowerShell 5.1 as Administrator** on the IIS server, return to the **source
folder**, and run the following. Substitute the real certificate thumbprint and
account name; the script prompts securely for the account password.

```powershell
cd C:\temp\OSD-Webservice
.\install\Install-OsdWebService.ps1 `
    -PublishPath           C:\inetpub\OsdWebService `
    -HttpsPort             8443 `
    -CertificateThumbprint 'AB12CD34EF56...' `
    -LogStoragePath        C:\OSDLogs `
    -AppPoolIdentity       'CORP\svc-osdweb'
```

The script creates the log folder, application pool, HTTPS website, and folder
permissions. The default website and application pool names are `OsdWebService`.
Configuration was already completed in step 4, so you do not need to generate
another key when the script prints its configuration reminder.

### 7. Verify the service before configuring clients

Use the FQDN on the certificate, **not `localhost`**, to avoid a certificate-name
mismatch:

```powershell
Invoke-RestMethod -Uri 'https://cm01-iis.corp.contoso.com:8443/health'
```

Expect `Healthy`. This endpoint does not require an API key and only confirms
the web application is running; it does not check MECM access or log storage.

Next, test the authenticated MECM query using the key saved in step 4:

```powershell
$apiKey = Read-Host 'Paste the API key configured in appsettings.json'
Invoke-RestMethod `
    -Uri 'https://cm01-iis.corp.contoso.com:8443/api/driverpackages' `
    -Headers @{ 'X-API-Key' = $apiKey }
Remove-Variable apiKey
```

After both requests succeed, configure the [WinPE client scripts](#winpe-client-scripts)
with the same service URL and API key. Verify a test upload is saved under
`C:\OSDLogs` before using the service in production task sequences.

### Moving an existing installation to port 8443

Changing the installer default does not update an already-installed IIS website.
You do not need to rerun the installer or republish the application for this:

1. In IIS Manager, select **Sites > OsdWebService > Bindings**.
2. Edit this site's HTTPS binding and change its current port to **8443** if
   necessary, keeping the correct certificate selected.
3. Leave the MECM website's port 443 binding and certificate unchanged.
4. Allow inbound TCP 8443 through the server and network firewalls for your clients.
5. Update all client/task sequence `-ServiceBaseUrl` values to
   `https://your-server.example.com:8443`.
6. Start the OSD website if necessary and repeat step 7 from a client machine.
   Remove obsolete firewall rules only after confirming no other service needs them.

### Updating an existing installation

Back up the deployed configuration securely before publishing another version:
publishing or copying files can overwrite `appsettings.json`. Stop the
`OsdWebService` application pool in IIS Manager before replacing application
files, restore your deployment-specific settings, then start the pool and repeat
step 7. Do not publish over a running deployment or accidentally replace the
configured key with the repository placeholder.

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
    -ServiceBaseUrl "https://cm01-iis.corp.contoso.com:8443" `
    -ApiKey         "your-api-key-here"
```

The script automatically reads `OSDComputerName` and `_SMSTSPackageName` from the TS environment.

### Get-DriverPackages.ps1 — driver selection

```powershell
# Find the right HP driver package for this model
$pkgs = .\Get-DriverPackages.ps1 `
            -ServiceBaseUrl      "https://cm01-iis.corp.contoso.com:8443" `
            -ApiKey              "your-api-key-here" `
            -FilterByManufacturer "HP"

$model = (Get-WmiObject Win32_ComputerSystem).Model
if ([string]::IsNullOrWhiteSpace($model)) {
    throw 'Unable to determine the client hardware model.'
}

$matches = @($pkgs | Where-Object {
    -not [string]::IsNullOrWhiteSpace($_.driverModel) -and
    $_.driverModel.Trim() -eq $model.Trim()
})
if ($matches.Count -ne 1) {
    throw "Expected one driver package for model '$model'; found $($matches.Count)."
}

$match = $matches[0]
$tsEnv = New-Object -ComObject Microsoft.SMS.TSEnvironment
$tsEnv.Value('OSDDriverPackageID') = $match.packageId
```

Selection uses a case-insensitive exact match between `driverModel` and
`Win32_ComputerSystem.Model`, ignoring surrounding whitespace, not the package name.
Blank models, missing matches, and multiple matches stop selection with an error.
If multiple OS/version packages exist for the same model, narrow the candidates
explicitly before selection; the example does not choose an arbitrary first result.
The package's `DriverModel` must contain the same model identifier reported by the
client; a friendly name or list of models will not match a different identifier.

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

The service queries `SMS_DriverPackage` and maps its `PackageSize` property to
the existing JSON field `sourceSizeKb`. `SourceSize` is not a property of this
WMI class; older builds that request it can fail with WMI "Not found" while
reading returned packages.

For the target site's `SMS_DriverPackage` schema, `DriverManufacturer` populates
`manufacturer` and `DriverModel` populates the separate `driverModel` field.
`name` remains the package's `Name`; `version` and `description` remain the
package metadata and may be empty. Manufacturer filtering in the client script
uses the `manufacturer` response field. The selection examples use
`$package.driverModel` to match the client's hardware model; `-FilterByName`
remains an optional package-name filter, not an automatic model match.
The SMS Provider must expose `DriverManufacturer` and `DriverModel` on this class;
verify those properties before deploying to another site's schema.

```json
[
  {
    "packageId":    "PS100042",
    "name":         "HP EliteBook 840 G10 - Win11 23H2",
    "version":      "1.0",
    "description":  "",
    "manufacturer": "HP",
    "driverModel":  "HP EliteBook 840 G10",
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
| `dotnet publish`: command could not be loaded / no .NET SDKs were found | Run `dotnet --list-sdks`. Install the .NET 8 SDK on the build machine, reopen PowerShell, and publish from the folder containing `OsdWebService.csproj`. The Hosting Bundle alone cannot publish. |
| Older installation script reports a syntax error at `?` | Use the updated installer, which removes the PowerShell 7-only conditional and supports Windows PowerShell 5.1. |
| 401 Unauthorized | Verify the `X-API-Key` header value matches `ApiKey` in appsettings.json |
| 500 on `/api/driverpackages` | Check IIS stdout log in `C:\inetpub\OsdWebService\logs\`. The app pool identity may lack SMS Admins membership. |
| WMI "Not found" in `GetPropertyValue` / `get_Item` when reading driver packages | Ensure the deployed build queries and reads `PackageSize`, not `SourceSize`. Rebuild and publish the corrected version; changing settings alone does not update the compiled WMI query. |
| Upload succeeds but file not found | Check `LogStorage:BasePath` NTFS permissions for the app pool identity. |
| WinPE cannot reach HTTPS endpoint | Ensure WinPE image includes `WinPE-WMI` and `WinPE-PowerShell`. Verify TLS cert is trusted (or use `-SkipCertificateValidation` in a lab). |
| `Compress-Archive` missing in WinPE | The script falls back to `System.IO.Compression.FileSystem` automatically. |
