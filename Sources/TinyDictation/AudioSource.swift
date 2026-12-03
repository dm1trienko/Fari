import Foundation

enum LiveAudioSource: Codable, Equatable {
    case microphone
    case system
    case applications([String])
}

struct AudioApplication: Identifiable, Equatable {
    let id: String
    let name: String
}
