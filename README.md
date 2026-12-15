# File Exp Improved

A Windows file explorer written in C# and WPF (.NET 8). It aims to be faster and easier to use than the default folder viewer, with built-in conversions, zip support, FTP, and themes.

It is not the default folder viewer. Registering it as one is not done.

## Requirements

- Windows 10 (19041) or Windows 11
- .NET 8 SDK to build (the project targets `net8.0-windows10.0.19041.0`)
- Microsoft Word and PowerPoint, only for the Word and PowerPoint conversions. Everything else works without Office.

## Build and run

```powershell
dotnet build FileExpImproved.csproj -c Release
dotnet run --project FileExpImproved.csproj -c Release
```

To open a folder directly, pass its path: `FileExpImproved.exe "C:\Users\me\Pictures"`.

To run the self-test, which opens the real window and runs checks, use `FileExpImproved.exe --selftest <result-file>`. Set `FE_VERIFY_DIR` to a folder to save screenshots there.

## Features

**Browsing**
- Details, small icons, large icons and extra large icons, chosen from the View dropdown.
- Real Windows icons and thumbnails, including the same folder icons as File Explorer.
- Tabs with a Windows-style title bar.
- A two-row toolbar and a preview pane that can be resized.
- Search filter and address bar (Ctrl+L to type a path).
- Show or hide hidden files.

**Actions**
- Cut, copy, paste, rename, new folder, delete to the Recycle Bin.
- Copy and move use the Windows progress dialog, with cancel.
- A wheel menu for the main actions, themes and conversions. Hold Q, move to a slice and release Q. Arrow keys and Enter also work.
- Right-click menu: Open, Open with..., Edit in Notepad, Cut, Copy, Paste, Rename, Move to Recycle Bin, Show in Explorer, Copy path, Properties, Create shortcut, Send to Desktop (shortcut), Open in new tab, Open in new window, Compress to zip, Convert to.

**Zip**
- Zip selected files or folders, and unzip a zip into a new folder. Unzip refuses entries that would be written outside the target folder.
- Browse inside a zip as if it were a folder.

**Conversions** (only the ones that fit the selected file)
- Pictures to PDF, to PNG and JPG, to Word and PowerPoint.
- PDF to PNG or JPG (one file per page), to PowerPoint and to text.
- Word to PDF, PNG, JPG and text. Word and PowerPoint to PDF, PNG and JPG.
- PowerPoint to PDF, PNG and JPG.
- Text files to PDF, Word and PowerPoint.

**Previews**
- Preview pane for pictures, text, PDF, Word and PowerPoint.

**FTP and FTPS**
- Connect, browse, download, upload files and folders, rename, delete, and create folders.
- Passwords are not stored.

**Themes and accessibility**
- Dark, Light, HUD, Sunset and High contrast. The chosen theme is remembered in `%APPDATA%\FileExpImproved\theme.txt`.
- Keyboard shortcuts for every main action, editable from F1.
- Text size (100% to 175%) in the action wheel, remembered between sessions.

**More tools**
- Batch rename with a pattern such as `photo_{n}`.
- Find duplicate files by content (size, then SHA-256), and recycle the extra copies.
- Compare this folder with another one.
- Merge several PDFs, or split a PDF into one file per page (pages are kept as pictures).
- PDF to Word (needs Microsoft Word installed).
- Preview: previous and next page for PDFs, zoom and rotate for pictures and PDF pages, and play, pause and stop for audio and video.
- Folder sizes are worked out in the background.

## Keyboard shortcuts

Press F1 to see every shortcut. You can change any of them there: press Change, then the new keys. Changes are saved in `%APPDATA%\FileExpImproved\hotkeys.txt`. Esc and holding Q (action wheel) are fixed.

Default shortcuts:

| Key | Action |
| --- | --- |
| F5 | Refresh |
| F2 | Rename |
| Delete | Move to Recycle Bin |
| Backspace | Up one folder |
| Alt+Left / Alt+Right | Back / forward (also the mouse side buttons) |
| Ctrl+L | Edit the address |
| Ctrl+F | Search in the folder |
| Ctrl+C / Ctrl+X / Ctrl+V | Copy / cut / paste |
| Ctrl+Shift+N | New folder |
| Ctrl+A | Select all |
| Ctrl+T / Ctrl+W / Ctrl+Tab | New tab / close tab / next tab |
| Q (hold) | Open the action wheel |
| Esc | Clear selection, or leave search |

## Known limits

- Undo covers rename, copy, move, delete, zip, unzip, merge and split, but not a copy that overwrote a file, or an operation cancelled part way.
- Share is not in the right-click menu.
- Blocked folders are not opened, and raw NTFS access is not used.
- Share, Quick access pinning and the entries that other programs add to the Windows menu are not in the right-click menu.
- SMB and UNC network shares with their own credentials are not handled.
- Light and High contrast themes have not been checked by eye on every screen.

## Project layout

- `MainWindow.xaml(.cs)`: the window, toolbar, navigation, menus and wheel.
- `Converter.cs`, `DocPreview.cs`, `PdfWriter.cs`: conversions and previews.
- `Archive.cs`, `ZipBrowse.cs`: zip create, extract and browse.
- `Native.cs`: Windows shell calls (file listing, icons, thumbnails, copy, Recycle Bin).
- `FtpSession.cs`, `FtpPath.cs`, `FtpLoginWindow.cs`: FTP and FTPS (uses FluentFTP).
- `Themes.cs`, `ThemedDialog.cs`, `RadialWheel.cs`: themes, dialogs and the wheel.
- `SelfTest.cs`: the checks run by `--selftest`.
