![GitHub Release Downloads](https://img.shields.io/github/downloads/JDawgTechie/Download-Manager/total?color=a855f7&labelColor=1e293b)

# Download Manager

Windows app for finding, downloading, and resuming files from links.

![Download Manager showing two sample packages, file properties, and the Links panel](docs/images/download-manager.png)

*Example download queue with the destination for a selected file.*

## Download

Get the Windows x64 ZIP from the [Releases page](https://github.com/JDawgTechie/Download-Manager/releases/latest). Extract it and open `Download Manager.exe`. The release includes `SHA256SUMS.txt` for verifying the ZIP.

See the [changelog](CHANGELOG.md) for changes in each release.

## Usage

1. Paste one or more URLs into **Links** and click **Find Files**. You can also use **Open Manifest** or drop a supported manifest, such as an NZB or Metalink, onto the window.
2. Choose an account when prompted. To add or edit a provider account, open **Settings** and use **Accounts**.
3. Select the files or packages you want, confirm **Save To**, and click **Download**. Double-click a path in the **Save To** column to open the folder in File Explorer.
4. To continue a stopped or interrupted transfer, select it and click **Download** again. The app reuses the saved partial data when the server supports resume.

For NZBs, choose an enabled Usenet account. For torrents, choose an enabled TorBox, Premiumize, Real-Debrid, or AllDebrid account. The selected cloud service handles the torrent, and Download Manager retrieves the files from that service.

When a site requires verification in your browser, follow the instructions shown by Download Manager.

### Per-Site Connection Settings

After adding a group to the queue, open **Settings** and choose its site under **Per-Site Connection Settings**. New profiles start with one simultaneous download and one chunk per download. Each site saves its own settings, so you can tune one site while keeping your preferred settings for others.

**Simultaneous Downloads** sets how many files from that site can run at once. **Chunks per Download** sets how many parts of a file the app can request in parallel when the server supports it. The **# Conn.** column shows active file connections and group totals. Use **Peak overlap on completed downloads** in Settings to see which combinations have worked for the selected site.

## Requirements

### Requirements to run the application

- Windows 10 or Windows 11 on a 64-bit PC.
- [.NET Framework 4.8](https://dotnet.microsoft.com/download/dotnet-framework/net48) or later. Windows includes it on [supported versions](https://learn.microsoft.com/en-us/dotnet/framework/get-started/system-requirements#client-operating-systems).
- An internet connection for downloads and enough free disk space for the files and any partial data. An enabled Usenet account is needed for direct NZB downloads.

### Requirements to build the application

- Windows with Visual Studio that supports `.slnx` solution files and the **.NET desktop development** workload.
- The **.NET Framework 4.8 targeting pack**, available in the Visual Studio Installer or the [.NET Framework 4.8 Developer Pack](https://dotnet.microsoft.com/download/dotnet-framework/net48).

## Build from source

On Windows, install Visual Studio with the .NET desktop development workload and the .NET Framework 4.8 targeting pack. Open `Download Manager.slnx`, select **Release**, and build the solution. The Windows x64 executable appears in `Download Manager/bin/Release`.

From PowerShell, `.\Tools\Build-FromSource.ps1` builds the same solution with Visual Studio's MSBuild.

## Licenses

[GNU General Public License, version 3](LICENSE). Copyright © 2026 JDawgTechie and contributors.
