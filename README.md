<img src="assets/icon.png" width="72" alt="">

# WingRackSwitch

Press **Select** on a Behringer WING channel, and Waves SuperRack opens the rack for that channel.

Free app for Windows and macOS. No MIDI setup, no loopMIDI. The interface is in English and Russian.

**[Download the latest version](https://github.com/dimos2/WingRackSwitch-app/releases/latest)** · [По-русски](#по-русски)

> Early version. Try it with your own console and session before you use it at a show. See [What has been tested](#what-has-been-tested).
>
> **You use it at your own risk.** The app comes with no warranty, and the author is not responsible for any damage or loss, including problems at a show, lost settings or damaged files. Back up your WING shows, SuperRack sessions and REAPER projects first.

## What it does

- **Channel → rack.** Set which channel opens which rack in a simple grid. Each SuperRack session keeps its own grid.
- **Plugins from the console.** Step through a rack's plugins with two buttons, and turn the knob you clicked in SuperRack with a console encoder.
- **Snapshots.** Previous and next from console buttons or computer hotkeys. WING scenes can recall the SuperRack snapshot of the same name.
- **Shows and names.** Loading a show on WING can load the SuperRack session of the same name. Racks can take the channel names.
- **Tempo.** Tap or turn it on the console.
- **Virtual soundcheck.** Play a REAPER recording through SuperRack and WING instead of the stage, then switch back to live.
- **REAPER.** Play, Stop, Record and markers from console buttons. Move Waves plugins with their settings between a REAPER project and a SuperRack session.

## What you need

- Behringer WING; tested on firmware 3.1
- Waves SuperRack SoundGrid or Performer, 15.12 or newer
- Windows 10/11, or macOS 13 or newer (Apple silicon or Intel)
- The console and the computer on the same network, with IPv6 left on (it is by default)

## Install

**Windows:** download `WingRackSwitch.exe` and run it. If the firewall asks, allow private networks.

**macOS:** unpack `WingRackSwitch-macOS.zip` and move the app to Applications. It is not notarized by Apple, so the first time right-click it and choose **Open**. Allow local network access if macOS asks.

## Set up

1. **SuperRack:** open Setup → Pro Link Console Remote → gear, choose **WING Rack Switch** and press **Assign**. The app must be running.
2. **Racks:** give every rack an input in SuperRack. A rack without an input cannot be opened.
3. **WING:** in the app, open **Connection**, press **Find on network**, then **Connect**.
4. **Patch:** click in the grid to link channels to racks. Press Select on the console to try it.
5. **Buttons and encoders (optional):** set them to MIDI (Note or CC) in WING's Custom Controls. Then press **Learn** on the app's **Console** tab and press the button on the console.

The **i** and **?** circles in the app explain each section.

## Good to know

- WING allows one OSC subscription at a time. Another app that uses it, such as TouchOSC, will disconnect this one.
- Two racks with the same first input cannot be told apart; the first one opens.
- Moving plugins between REAPER and SuperRack works only with SuperRack closed. The previous version of a file is kept next to it as `.bak`.
- The app sends nothing to the internet. Settings and logs stay on your computer.

## What has been tested

| | |
|---|---|
| Opening racks, switching plugins, turning knobs | Tested with SuperRack Performer 15.12 |
| Select, channel names, scenes, console buttons | Tested on WING with firmware 3.1 (macOS) |
| Virtual soundcheck | An earlier version was tested on a live WING (macOS); the current switching method was not |
| Latest changes to saving scenes | Not tested on a live WING |
| Windows: REAPER ⇄ SuperRack, a grid per session | Not tested with real projects and sessions |

## Something wrong?

Open an [issue](https://github.com/dimos2/WingRackSwitch-app/issues) with your WING firmware, SuperRack version and what you pressed.

**Monitor → Create report** saves a zip with logs and settings on your desktop. It contains the names of your shows, scenes and channels and your network addresses. Issues are public, so look through it before attaching.

## По-русски

Нажимаете **Select** на канале Behringer WING, и Waves SuperRack открывает рэк этого канала. Ещё: переключение плагинов и снапшотов с пульта, темп, виртуальный саундчек и управление REAPER. Программа бесплатная, работает на Windows и macOS, интерфейс есть на русском.

1. [Скачайте последнюю версию](https://github.com/dimos2/WingRackSwitch-app/releases/latest). На маке первый запуск: правая кнопка → «Открыть».
2. В SuperRack: Setup → Pro Link Console Remote → шестерёнка → **WING Rack Switch** → **Assign**. Программа должна быть запущена.
3. Назначьте каждому рэку вход в SuperRack.
4. В программе: **Подключение** → **Найти в сети** → подключитесь к пульту.
5. На вкладке **Патч** отметьте, какой канал открывает какой рэк.

Это ранняя версия: проверьте её на своём пульте до концерта.

**Вы пользуетесь программой на свой риск.** Она предоставляется «как есть», без гарантий. Автор не несёт ответственности за любой ущерб, включая сбои на концерте, потерю настроек и повреждение файлов. Заранее сделайте копии шоу WING, сессий SuperRack и проектов REAPER.

## Build from source

- **Windows:** .NET 8 SDK, then `dotnet publish WingRackSwitch/WingRackSwitch.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish`. Checks: `dotnet test WingRackSwitch.Tests/WingRackSwitch.Tests.csproj` (on Windows).
- **macOS:** Command Line Tools, then `mac/build.sh`. It runs the checks first; the app is `mac/build/WingRackSwitch.app`.

| Path | What is there |
|---|---|
| `WingRackSwitch/` | Windows app (C#, WPF) |
| `mac/` | macOS app (Swift, SwiftUI) |
| `docs/wing-osc-notes.md` | Notes on WING's OSC |
| `tools/wing_sim.py`, `tools/reaper_sim.py` | Simulators for trying the app without a console or REAPER |

## License

Free to use, including at paid shows. Do not modify, resell or re-upload it without permission; share a link to this page instead. Full terms: [LICENSE](LICENSE). The source code is here to read; it is not open source.

This is an independent project, not affiliated with or endorsed by Behringer / Music Tribe, Waves Audio or Cockos. WING, SuperRack, SoundGrid, ProLink and REAPER are trademarks of their owners.
