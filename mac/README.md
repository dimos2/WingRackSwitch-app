# WingRackSwitch for macOS

What the app does and how to set it up: [main README](../README.md).

## Build

Needs macOS 13 or newer and the Command Line Tools (`xcode-select --install`); Xcode is not needed.

```
cd mac
./build.sh
```

The script runs the logic checks, then builds `build/WingRackSwitch.app` and the console tool
`build/prolink-check` for this Mac's processor. `ARCHS="arm64 x86_64" ./build.sh` builds for both
processors, `./build.sh debug` without optimisation.

The app is signed ad-hoc and not notarized: on another Mac, right-click it and choose Open.

Settings: `~/Library/Application Support/WingRackSwitch/config.json`.
Logs: `~/Library/Logs/WingRackSwitch`.
