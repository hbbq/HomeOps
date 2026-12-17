# Forever Art lock screen · 17 December 2026

## Compatibility and observed behavior

Tested on Windows 10 Pro 22H2, build 19045.6466, in the owner's interactive session (session 1). No forced picture or personalization block was found in the checked Windows policy keys. The first choice, [LockScreen.SetImageFileAsync](https://learn.microsoft.com/en-us/uwp/api/windows.system.userprofile.lockscreen.setimagefileasync), worked from native 64-bit Windows PowerShell. Microsoft excludes x86 console calls on x64. The worker rejects session zero, noninteractive and mismatched hosts. It runs under HomeOps' own account and never impersonates another user. No install, policy edit or administrator access was needed.

The owner confirmed generation 33 on Win+L. For a second test we restored the original Windows picture, waited six seconds after LogonUI appeared and applied the art. WinRT read back the art path while LogonUI was still present. **The owner saw the already visible picture change without unlocking.** This verifies live refresh on this PC. Other builds, sleep, signed-out screens and remote sessions were not tested.

## Operation

With Operations enabled, set `Operations:ForeverArtLockScreen:Enabled` (default false) and restart HomeOps. The managed Development profile here uses a per-user override. From the HomeOps root in Windows PowerShell:

```powershell
dotnet user-secrets set Operations:ForeverArtLockScreen:Enabled true --project src/HomeOps.Api
..\bq.ps1 stop homeops
..\bq.ps1 start homeops
(Invoke-RestMethod http://localhost:54110/api/operations/physical-display).foreverArtLockScreen
```

At startup and once a minute the worker reads only the successful forever-art head from GET /api/status at http://127.0.0.1:54140 and GET /api/image/{id} for a changed ID. Proxies and redirects are disabled. The original PNG passes a size limit, signature, published SHA-256 and Windows image decode check. Windows handles aspect-preserving placement and may crop edges. There are no generation requests, desktop changes or BQArt writes.

Two alternating PNG files and an atomically replaced applied.json under `%LOCALAPPDATA%\HomeOps\ForeverArt` retain the last successful ID, sequence and UTC time. Errors appear in the local display diagnostics and retry on the next poll. The same saved ID is skipped across restarts, including after a manual picture change. To force a fresh application, rename applied.json with HomeOps stopped.

## Deployment and restoration

Managed HomeOps restarted ready with synchronization enabled. Diagnostics showed generation 33 available and applied at 16:23:07 UTC without error. The solution built with NuGet vulnerability feed warnings (NU1900). All 27 focused lock screen and physical display controller tests passed. New-generation handling was exercised with a simulated feed.

To disable, repeat the commands above with `false`. This leaves the picture in place. Windows switched off Spotlight when setting the picture. To restore the original mode, choose **Settings → Personalization → Lock screen → Background → Windows spotlight** after disabling. Slideshow was off. The prior static fallback was `C:\Windows\Web\Screen\img100.jpg`, also saved locally as `%LOCALAPPDATA%\HomeOps\ForeverArt\original.jpg`. Select **Picture → Browse** for that image instead. Spotlight chooses its own next picture.
