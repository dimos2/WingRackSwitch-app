// swift-tools-version:5.8
import PackageDescription

let package = Package(
    name: "WingRackSwitch",
    platforms: [.macOS(.v13)],
    products: [
        .executable(name: "WingRackSwitch", targets: ["WingRackSwitch"]),
        .executable(name: "prolink-check", targets: ["prolink-check"]),
    ],
    targets: [
        // Protocols and app logic, no UI: shared by the app and the console check.
        .target(name: "WingCore"),
        .executableTarget(name: "prolink-check", dependencies: ["WingCore"]),
        .executableTarget(name: "WingRackSwitch", dependencies: ["WingCore"]),
    ]
)
