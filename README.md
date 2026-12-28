<img src="assets/icon.png" width="72" alt="">

# WingRackSwitch

Press **Select** on a Behringer WING channel, and Waves SuperRack opens the rack for that channel.

Free app for Windows and macOS. No MIDI setup, no loopMIDI. The interface is in English and Russian.

**[Download the latest version](https://github.com/dimos2/WingRackSwitch-app/releases/latest)** · [По-русски](#по-русски)

> Early version. Try it with your own console and session before you use it at a show. See [What has been tested](#what-has-been-tested).
>
> **You use it at your own risk.** The app comes with no warranty, and the author is not responsible for any damage or loss, including problems at a show, lost settings or damaged files. Back up your WING shows, SuperRack sessions and REAPER projects first.

![Patch tab: a grid that links WING channels to SuperRack racks](assets/patch.png)

## What it does

- **Channel → rack.** Set which channel opens which rack in a simple grid. Each SuperRack session keeps its own grid.
- **Plugins from the console.** Step through a rack's plugins with two buttons, and turn the knob you clicked in SuperRack with a console encoder.
- **Snapshots.** Previous and next from console buttons or computer hotkeys. WING scenes can recall the SuperRack snapshot of the same name.
- **Shows and names.** Loading a show on WING can load the SuperRack session of the same name. Racks can take the channel names.
- **Tempo.** Tap or turn it on the console.
- **Virtual soundcheck.** Play a REAPER recording through SuperRack and WING instead of the stage, then switch back to live.
- **REAPER.** Play, Stop, Record and markers from console buttons. Move Waves plugins with their settings between a REAPER project and a SuperRack session.

| Console buttons and encoders | Virtual soundcheck |
|---|---|
| ![Console tab: Learn buttons for plugins, snapshots, tempo and REAPER](assets/console.png) | ![Soundcheck tab: the WING patch and the REAPER project](assets/soundcheck.png) |

<sub>macOS version with a simulated console and made-up names.</sub>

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

## Set up REAPER

You need this only for the REAPER buttons and the virtual soundcheck.

### Control REAPER from the console

1. In REAPER, open **Preferences → Control/OSC/web → Add** and choose **OSC (Open Sound Control)**.
2. Fill in:

   | Setting | Value |
   |---|---|
   | Pattern config | Default |
   | Mode | Configure device IP+local port |
   | Device IP | `127.0.0.1`, or the address of the computer running WingRackSwitch |
   | Device port | `9000` |
   | Local listen port | `8000` |

3. In the app, open **Connection → REAPER** and turn on **REAPER link**. If REAPER is on another computer, enter its IP address there.
4. On the **Console** tab, find **REAPER transport**. Press **Learn** next to Play, Stop, Record or a marker, then press the button on WING.

The icon next to each button tests the command without the console.

### Record and play back a soundcheck

1. In REAPER, choose the audio device that WING is connected through: WING's USB, or the SoundGrid driver for the module.
2. In the app, open **Soundcheck**, read the patch with **From console** or **Scene…**, and choose the output group: Module, ExpCrd or USB.
3. Press **Create…** next to **New project from the patch**. The project has a named track for each output, with its input already set. Record the show in it.
4. Check **First playback input** in the app: by default 1 for USB and 33 for Module and ExpCrd. If SuperRack Performer returns its racks over the same USB, set it to the first input those racks do not use.
5. Press **From project…** next to **Soundcheck copy**, and open the new "Soundcheck" project in REAPER. Your original project is not changed. If you change the first playback input later, make the copy again.
6. Press **Start soundcheck**, then play the project. The same button brings the live sound back.

**Module and ExpCrd** also need routing in your SoundGrid software, which the app cannot see: console output 1 to driver input 1 and so on for recording, and driver output 1 to the first playback input and so on for playback.

Do not save a WING scene during the soundcheck: it would store the playback instead of the stage.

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

![Вкладка «Патч»: какой канал WING открывает какой рэк](assets/patch-ru.png)

### Как настроить REAPER

**Кнопки Play, Stop, Record с пульта**

1. В REAPER: **Preferences → Control/OSC/web → Add → OSC (Open Sound Control)**.
2. Pattern config: **Default**. Mode: **Configure device IP+local port**. Device IP: `127.0.0.1`, если REAPER на том же компьютере. Device port: `9000`. Local listen port: `8000`.
3. В программе: **Подключение → REAPER**, включите **Связь с REAPER**.
4. На вкладке **Пульт** найдите **Транспорт REAPER**, нажмите **Обучить** у нужной команды, затем кнопку на WING.

**Запись и виртуальный саундчек**

1. В REAPER выберите звуковое устройство, через которое подключён WING: его USB или драйвер SoundGrid.
2. В программе на вкладке **Soundcheck** прочитайте патч с пульта или из сцены и выберите группу выходов: Module, ExpCrd или USB.
3. Создайте новый проект из патча и запишите в него концерт.
4. Проверьте **первый вход воспроизведения**: обычно 1 для USB и 33 для Module и ExpCrd. Если SuperRack Performer возвращает рэки по тому же USB, укажите первый вход, который они не занимают.
5. Сделайте **копию для Soundcheck** и откройте её в REAPER. Исходный проект не меняется. Если потом поменяете первый вход, сделайте копию заново.
6. Включите саундчек в программе и запустите проект. Та же кнопка вернёт живой звук.

Для **Module и ExpCrd** нужна ещё маршрутизация в программе SoundGrid: выход пульта 1 на вход драйвера 1 и так далее для записи, выход драйвера 1 на первый вход воспроизведения и так далее для саундчека.

Не сохраняйте сцену WING во время саундчека: в неё попадёт воспроизведение вместо сцены.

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
