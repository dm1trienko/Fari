// swift-tools-version: 6.0
import Foundation
import PackageDescription

let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
let engineBuild = root.appendingPathComponent(".build/vendor/target/release").path

let package = Package(
    name: "TinyASRDictation",
    platforms: [.macOS(.v14)],
    products: [
        .executable(name: "TinyDictation", targets: ["TinyDictation"]),
        .executable(name: "fari-mcp", targets: ["FariMCP"])
    ],
    targets: [
        .systemLibrary(name: "CTinyASR"),
        .executableTarget(
            name: "TinyDictation",
            dependencies: ["CTinyASR"],
            linkerSettings: [
                .unsafeFlags(["-L", engineBuild]),
                .linkedLibrary("tinyasr"),
                .linkedFramework("Security")
            ]
        ),
        .executableTarget(name: "FariMCP")
    ],
    swiftLanguageModes: [.v5]
)
