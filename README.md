# MCC Theater Capture

Play and export MCC Theater films from Halo 3, Halo: Reach, Halo 4, and Halo 2 Anniversary multiplayer. Export full matches or multikill highlights as MP4 or MOV with game audio.

Every game exports at 60 or 120 fps: full matches, samples and multikill highlights. At 120 fps the game renders a true in-between frame for each 60 Hz film tick. **Smooth scoped aim** (Halo 3) evens out the jitter that rounded film aim causes when zoomed in.

![Record tab with sequence and export settings in MCC Theater Capture](docs/screenshots/record.jpg)

Requires Windows x64, an installed copy of MCC with the matching game content, and original Theater films. Only supported MCC engine builds work; game files are not included.

Extract the complete release ZIP and open `MCCTheaterCapture.exe`. Add films from **Library**, arrange the sequence on **Record**, choose export settings, and click **Start export**. Keep the app open until the export finishes.

The app checks GitHub for a new release when it opens and every six hours after that. It downloads updates in the background, pausing while a recording, scan or export runs. Click **Update ready: Restart** to install, or let it install when you next close the app. `UserData` is never changed. Versions 0.4.1 and earlier have no updater, so replace those by hand once.

Browse your Theater films and add them to the sequence from the library. **Rescan** (or F5) picks up films saved since the library was opened.

![Film library in MCC Theater Capture](docs/screenshots/library.png)

Flip the switch on the **Auto Clipping** tab to preserve completed Halo 3, Reach, Halo 4 and Halo 2 Anniversary autosaves and find Double Kills or better without opening Theater; the dot on the tab shows whether it is on. Choose **Export a clip** to make MP4 clips at your chosen resolution and quality with game audio in the background as soon as each film is scanned, even while MCC is still open. Keep the app open; monitoring and unfinished exports resume when you reopen it. Every automatic clip is saved into the `Clips` folder inside your recordings folder, named by date, game, map and medal; multikill clips you export from the Record tab go there too, and full films are saved in the recordings folder itself. **Change…** picks a different recordings folder. Use **Activity & settings** to review results, export individual matches, change the minimum multikill or open saved films. The minimum applies to newly discovered films; exports include three seconds before and after each multikill.

![Auto Clipping tab with monitoring settings and clip files in MCC Theater Capture](docs/screenshots/auto-clipping.png)

Monitoring includes current autosaves for every supported title and Movie files written since it was first enabled. It preserves original bytes in `UserData/Monitoring`, deduplicates identical copies, and keeps its queue separate from your manual sequence. It stops ingesting at 20 GB of archived films or when less than 1 GB would remain free; use **Saved films** to free space. Keep source films for pending exports. Reach, Halo 4 and H2A scans need the MCC map folder to be set. Use **Clip files** to play, rename or delete exported clips.

Monitoring regression checks: `dotnet run --project tests/Monitoring/MonitoringTests.csproj -c Release`.

Standalone packages include .NET, WebView2, FFmpeg, and FFprobe. Keep the extracted folder together. Recordings, settings, and caches created under `UserData` are personal and should not be shared with the app.

See [Build](docs/BUILD.md) for source builds and packaging. Third-party notices are in `deps/` and `native/THIRD_PARTY_LICENSES.txt`; packaged notices are in `licenses/`.
