# HandPeg

[![Latest release](https://img.shields.io/github/v/release/gitclanged/HandPeg?label=release)](https://github.com/gitclanged/HandPeg/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64%20%7C%20ARM64-0078D4)](#download)
[![.NET 10](https://img.shields.io/badge/.NET-10%20WPF-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](LICENSE)

HandPeg is a Windows video editor for turning multi-track gameplay recordings and stream VODs into vertical shorts or
clean cuts. Every track is decoded and composited on the graphics card, so long recordings with many cuts play and scrub
without the timeline lagging.

![HandPeg 6.1 editing a vertical Overwatch short: the gameplay frame with its layer gizmo and caption in the player, the Effects pane's Speed & Time card above Blur and Denoise, the Color Studio's Lift, Gamma and Gain wheels over the Master curve and live YRGB histogram, the Project Settings button (1440p30 9:16 · BT.709 · 48 kHz) in the header, the Sequence Overview Scrubber's strip of pictures and waveform, and the Timeline's filmstrip clips with their HUD Cutout Sub-Lanes](docs/screenshots/workspace-v6.1.png)

![The Project Settings flyout (new in 6.1) open from the editor header: Aspect & Resolution presets with 9:16 and 1440p chosen beside a live canvas preview, Smart Reframe and Drop Scaling, Frame Rate, Color Space, Sample Rate, Loudness Target and Pixel Aspect, the Canvas Background pills, a Sequence Health line with Match First Clip, and Save as Default for New Projects](docs/screenshots/project-settings-v6.1.png)

![Settings regrouped by purpose in 6.1: the General category's About HandPeg card at version 6.1.0 with Check for Updates, the Appearance, Workspace and Projects and saving cards, the category list on the left, and the live theme preview on the right](docs/screenshots/settings-v6.1.png)

![HandPeg 6.0 on its Direct3D 12 engine: a vertical gameplay frame with its layer gizmo in the player, the Effects pane's Speed & Time card with the Speed Ramp graph above Blur and Denoise, the Color Studio's Lift, Gamma and Gain wheels over the Master curve and live YRGB histogram, the Sequence Overview Scrubber's strip of pictures and waveform, and the Timeline's cut clips with their HUD Cutout Sub-Lanes](docs/screenshots/workspace-v6.0.png)

![The editor edge to edge with three project tabs in the title bar (Ranked Highlights, Clutch Round and Shorts Cut), a vertical gameplay frame with its caption in the player, the Live Encoded Preview eye on the player's transport bar, the Sequence Overview Scrubber's strip of pictures and waveform, the Timeline's video clip with its filmstrip, waveform and HUD Cutout Sub-Lanes, and the Effects and Media panes](docs/screenshots/workspace-v5.4.png)

![The first start's two-screen welcome, step 2 of 2: GPU & NPU Roles measured in the background in 0.4 s, with the Compositor, Decode, Background and Export cards and their decode speed and bus rate, the NPU detected; beside it the Default Export's hardware video encoder, the audio encoder, and the Behaviour check boxes](docs/screenshots/first-run-v5.5.png)

![Closing HandPeg with two project tabs open: one dialog lists Ranked Highlights, shown as saved, and Clutch Round, checked because it has unsaved changes, with Save Checked & Close, Keep Suspended for Next Launch, Discard & Close and Cancel](docs/screenshots/exit-tabs-v5.5.png)

![The Layout selector open over the editor: five built-in layout cards with Standard Editing marked Default and in use, the Vertical Creator Split among them, the theme swatches below, and a footer with the "Each project tab remembers its own layout" check box, "+ New Side Window" and "Save Current Layout..."](docs/screenshots/layout-selector-v5.4.png)

![The Export tab's three columns under the player: Preset & Format with the Export Presets selector on YouTube Shorts and a hardware H.264 encoder; Quality, Bitrate & Resolution at 1080 x 1920 with the project's frame rate; and Audio & Output with the project's sample rate, the Live Encoded Preview button and the Projected Output summary](docs/screenshots/export-tab-v5.4.png)

![The editor with a gameplay recording open: a vertical frame in the player with its layer gizmo, the Effects pane's Speed & Time card with the new Speed Ramp graph beside the Color Studio's wheels and YRGB curves, and the Timeline's cut clips with their HUD Cutout Sub-Lanes](docs/screenshots/timeline-workspace-v5.7.png)

![Right-clicking a cut seam on the Timeline: the seam is selected and its own menu offers Add Crossfade (Ctrl+T), Crossfade Length, Audio Curve, Roll Cut 1 Frame Earlier or Later, Roll Cut to Playhead and Heal Through-Edit](docs/screenshots/seam-menu-v5.7.png)

![The Color Studio as a three-column deck beside the player: Lift, Gamma and Gain wheels above the Color Match card with Pick Target, Reference and Match Strength; the Master curve lifted over the live YRGB histogram of the graded picture, with its YRGB, RGB and Luma pills; and Basics & LUT with a warmer Temperature, more Contrast and Saturation, while the vertical gameplay frame shows in the player](docs/screenshots/color-studio-deck-v5.6.png)

![The Cutout Studio opened from the Timeline on a video with an older Overwatch preset: its three Cutouts listed by name (Killfeed with 2 shapes, Health & Name with 4, Abilities & Ammo with 6), their outlines traced over a still of the game, the Source Navigator and Output Stage beside it, and the Game Preset Name filled in as Overwatch](docs/screenshots/cutout-studio-v5.6.png)

![The audio tools while playing: the Master Meter pane's live levels, and the Audio tab's master mix, master fader and momentary, short-term and integrated LUFS with true peak](docs/screenshots/audio-suite-v5.2.png)

![The 3D Exploded View: the layer stack fanned out in depth inside its depth rails, the video, its HUD Cutouts, the Background Blur and the captions each on a plane of its own, and the panel with its spacing slider and its mouse, touchpad and touch hints](docs/screenshots/exploded-3d-v5.3.png)

## Main workflows
- **Project tabs.** Keep several projects open in the title bar, browser-style (Ctrl+T, Ctrl+W, Ctrl+Tab, drag to
  reorder). A tab you have been in stays live in memory, so switching back is a swap rather than a reload. Each tab keeps its
  own window layout and its own 3D view and camera. Closing HandPeg asks only when a tab holds unsaved work, and the tab in
  front keeps a crash-recovery copy while you edit.
- **Timeline feel.** A true 4x Spring-Zoom around the pointer while you drag, right-click menus that match what
  you clicked (fade, cut seam, gain line or clip), live looping previews of fades and transitions on hover, drag-overlap
  crossfades and selectable seams, Top & Tail (`Shift+Q` / `Shift+E`), Ctrl+drag clones, a frame-exact cursor-locked scrub and a
  Slice-Preview ribbon of neighbouring frames when you scrub slowly.
- **Smart Render Cache and Project Settings (new in 6.1).** Finished frames bake in the background, only while you are idle,
  into a compressed cache on your SSD that streams back to the graphics card, shown as a bar over the Timeline. The header's
  Project Settings flyout sets aspect, resolution, frame rate (clips re-snap to the new frame grid in one Undo step), colour
  space, loudness target and canvas background, with a Sequence Health line and one-click Match First Clip.
- **AI VOD Chapters (new in 6.1).** Scan a stream VOD to chapter it by game and by match, lobby or scoreboard, then extract a
  match to its own tab, strip dead air or queue every match. AI jobs show in the title bar with Cancel, and run on the primary
  graphics card first.
- **On-device AI (new in 6.0).** AI runs in a process of its own on DirectML (and the NPU of ARM64 PCs): Smart Lasso
  cuts a subject out with one click, RIFE frame interpolation smooths slow motion, Unpack AI Audio Stems splits a recording into
  Voice / Comms, Game SFX, Music and Drums / Bass Sub-Lanes, and the Key Studio keys green and blue screens with a 4-Up matte view.
  Models download the first time they are needed.
- **Tethers and nested tracks.** Drop a clip on another clip's bottom band to tether it (a webcam that follows its gameplay
  clip in time), and drag a track's header onto another's to nest it as a Sub-Lane. Fast drags glide over tracks; a short rest
  drops the clip where the pointer is.
- **Layouts made for the job.** The Layout button opens visual cards of the built-in layouts (Standard Editing, Vertical &
  Shorts Studio, the new Vertical Creator Split and others) and your own. `☆ Set Default` picks the one HandPeg opens in. Every
  studio (Subtitle Studio, Voiceover Studio, Render Queue, Video Scopes) is a pane you can dock anywhere or tear off into a
  side window on another monitor.
- **Project Media and a source cutter.** Files dropped on the Media Browser go into the project's own bin. Grid, List and
  Filmstrip views, the last with In/Out marks and J/K/L, cut sub-clips straight onto the timeline.
- **One Export tab.** Platform & Social, Studio & Archive and Audio Only presets in three columns, every encoder at its
  slowest, best step by default (Fast Proxy at its fastest). The Live Encoded Preview, on the player bar, shows the picture as
  the export would encode it, with a magnifier.
- **Track Preset Nodes and the Cutout Studio.** Set a Game Preset on a track and every clip on it, or dropped onto it,
  gets that preset's frame, HUD Cutouts and blurred background. Built-in vertical presets include Overwatch Vertical and
  Fortnite Vertical, made from real hand-built ones. Draw your own game's HUD pieces in the Cutout Studio
  (pen, rectangle, ellipse, slant; zoom up to 64x with a pixel grid, pan with a right-drag or the Source Navigator's
  picture of the whole frame) and save them as a preset. It opens on every Cutout of the selected video, older presets'
  picture masks traced into editable outlines.
- **Voiceover recording.** The Voiceover Studio records the microphone through Windows itself (no FFmpeg), places each take
  on the timeline where you pressed Record, and marks it as a voice so other sounds duck under it.
- **Color Studio.** Wheels, curves and the Basics & LUT card side by side in three columns on a wide pane, the curves drawn
  over a live YRGB histogram of the graded picture (Ctrl + Click on the player drops a curve point at that pixel's tone).
  Color Match grades one clip to look like another by two clicks, blended in with Match Strength, and holding `\` shows the
  picture before the grade.
- **Speed & Pitch.** Play a clip from 0.10x to 16x or shape it with a keyframed Speed Ramp, with Smooth Slow-Mo's optical-flow in-between frames and sound that keeps
  its pitch; Ripple Timeline moves the clips after it to fit.
- **Multi-track audio.** Each audio stream of a recording gets its own Sub-Lane under its clip. Studio Voice (denoise,
  presence and a broadcast leveller in one card), a De-Esser and a parametric EQ are effect cards; the Master Meter pane
  shows live LUFS and true peak beside a master fader.
- **GPU compositor.** A Direct3D 12 compositor (new in 6.0) in a process of its own decodes and draws every track and effect, and
  exports frame-exact; a driver fault restarts it without taking the editor down. Layers can tilt in 3D, and the 3D
  Exploded View fans the stack out by depth (pinch to zoom and two-finger scroll to orbit on a touchpad or touch screen).
  Test Playback & A/V Sync (on the welcome's second screen, or in Settings) measures every frame your display shows against
  the sound in under a minute, and the welcome rates the PC from S to F for compositing, decoding, background work and export.
- **Project bundles and OBS recordings.** Save a project and its media as one `.hpb` file (stored, not re-encoded; long
  recordings can be trimmed to the parts in use). Split an OBS side-by-side recording into gameplay and facecam in one
  step.

## Download
From the [latest release](https://github.com/gitclanged/HandPeg/releases/latest):

- `HandPeg-win-Setup.exe`: the installer (Windows 10 or 11, x64). It updates itself.
- `HandPeg-win-arm64-Setup.exe`: the native installer for Windows on ARM (Snapdragon PCs). It updates itself from the ARM64
  releases.
- `HandPeg-6.1.0-win-x64-Portable.zip` (about 7 MB): unzip and run `HandPeg.exe`.
- `HandPeg-6.1.0-win-arm64-Portable.zip` (about 7 MB): the same for Windows on ARM.

HandPeg runs on Microsoft's .NET 10 Desktop Runtime, and neither the installers nor the zips need it installed first. On a PC
without it (an older .NET such as .NET 8 is not enough), `HandPeg.exe` asks the first time it starts: download .NET 10 for
HandPeg alone (recommended: no admin rights, kept in `%LOCALAPPDATA%\HandPeg\dotnet` for an installed copy, which the
uninstaller removes, or in `portable\dotnet` for a portable copy), or install it for every program with Microsoft's own installer
(asks for admin rights). Either way it is checked against Microsoft's published SHA-512 hashes, and no script runs (a locked-down
PC that blocks `.cmd` and PowerShell files still starts it). A portable copy keeps everything it writes in the `portable` folder
beside `HandPeg.exe`. The first start then downloads FFmpeg (and, for captions, whisper.cpp), pinned to builds tested with this
version.

## Building from source
```
dotnet build HandPegApp.csproj
powershell -NoProfile -ExecutionPolicy Bypass -File tools\GoldenTests.ps1
```
Building needs the .NET 10 SDK. `tools\README.md` describes the developer tools (golden tests, the A/V sync check, the start-up
benchmark). The `HandPeg.exe` of the installers and the portable zips is a native program (`tools\PortableBootstrap`, NativeAOT):
publishing it needs Visual Studio's C++ build tools, with the ARM64 and x64 compilers.

## License
MIT: see [LICENSE](LICENSE).
