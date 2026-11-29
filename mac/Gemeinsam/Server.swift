import Foundation

/// Gemeinsame Einstellungen von App und Finder-Erweiterung (App-Gruppe).
enum Einstellungen {
    static var gruppe: String {
        Bundle.main.object(forInfoDictionaryKey: "AppGruppe") as? String ?? "wolkenwerk"
    }
    static var speicher: UserDefaults { UserDefaults(suiteName: gruppe) ?? .standard }

    static var server: String {
        get { speicher.string(forKey: "server") ?? "http://192.168.1.30:8070" }
        set { speicher.set(newValue, forKey: "server") }
    }
    static var passwort: String {
        get { speicher.string(forKey: "passwort") ?? "" }
        set { speicher.set(newValue, forKey: "passwort") }
    }
    static var eingerichtet: Bool {
        get { speicher.bool(forKey: "eingerichtet") }
        set { speicher.set(newValue, forKey: "eingerichtet") }
    }
}

struct Ort: Decodable {
    let id: String
    let name: String
    let art: String
    let nas: String?
    let freigabe: String?
    let nur_lesen: Bool?

    var nasName: String { (nas ?? "").isEmpty ? "Weitere" : nas! }
    var ganzeNas: Bool { art == "smb" && (freigabe ?? "").isEmpty }
    var nurLesen: Bool { nur_lesen ?? false }
}

struct Eintrag: Decodable {
    let name: String
    let ordner: Bool
    let groesse: Int64
    let geaendert: Double
}

private struct ListeAntwort: Decodable { let eintraege: [Eintrag] }
private struct FehlerAntwort: Decodable { let fehler: String }

struct ServerFehler: Error, LocalizedError {
    let status: Int
    let text: String
    var errorDescription: String? { text }
}

/// Spricht mit dem Wolkenwerk-Server auf dem NUC.
final class Server {
    let basis: URL
    private let passwort: String
    private let session: URLSession

    init() {
        basis = URL(string: Einstellungen.server.trimmingCharacters(in: CharacterSet(charactersIn: "/ ")))
            ?? URL(string: "http://192.168.1.30:8070")!
        passwort = Einstellungen.passwort
        let konfig = URLSessionConfiguration.default
        konfig.timeoutIntervalForRequest = 60
        konfig.timeoutIntervalForResource = 60 * 60
        session = URLSession(configuration: konfig)
    }

    private func anfrage(_ pfad: String, _ werte: [String: String] = [:], methode: String = "GET") -> URLRequest {
        var teile = URLComponents(url: basis.appendingPathComponent(pfad), resolvingAgainstBaseURL: false)!
        if !werte.isEmpty { teile.queryItems = werte.map { URLQueryItem(name: $0.key, value: $0.value) } }
        var r = URLRequest(url: teile.url!)
        r.httpMethod = methode
        if !passwort.isEmpty {
            let kennung = Data("wolkenwerk:\(passwort)".utf8).base64EncodedString()
            r.setValue("Basic \(kennung)", forHTTPHeaderField: "Authorization")
        }
        return r
    }

    private func pruefen(_ antwort: URLResponse, _ daten: Data) throws {
        guard let http = antwort as? HTTPURLResponse else { return }
        if !(200..<300).contains(http.statusCode) {
            let text = (try? JSONDecoder().decode(FehlerAntwort.self, from: daten).fehler) ?? "HTTP \(http.statusCode)"
            throw ServerFehler(status: http.statusCode, text: text)
        }
    }

    private func json<T: Decodable>(_ r: URLRequest) async throws -> T {
        let (daten, antwort) = try await session.data(for: r)
        try pruefen(antwort, daten)
        return try JSONDecoder().decode(T.self, from: daten)
    }

    private func senden(_ pfad: String, _ inhalt: [String: String]) async throws {
        var r = anfrage(pfad, methode: "POST")
        r.setValue("application/json", forHTTPHeaderField: "Content-Type")
        r.httpBody = try JSONSerialization.data(withJSONObject: inhalt)
        let (daten, antwort) = try await session.data(for: r)
        try pruefen(antwort, daten)
    }

    func orte() async throws -> [Ort] { try await json(anfrage("api/orte")) }

    func liste(ort: String, pfad: String) async throws -> [Eintrag] {
        let a: ListeAntwort = try await json(anfrage("api/liste", ["ort": ort, "pfad": pfad]))
        return a.eintraege
    }

    /// Lädt eine Datei in eine temporäre Datei.
    func laden(ort: String, pfad: String) async throws -> URL {
        let (tmp, antwort) = try await session.download(for: anfrage("api/datei", ["ort": ort, "pfad": pfad]))
        if let http = antwort as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
            throw ServerFehler(status: http.statusCode, text: "Laden fehlgeschlagen (HTTP \(http.statusCode))")
        }
        let ziel = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.moveItem(at: tmp, to: ziel)
        return ziel
    }

    func hochladen(ort: String, pfad: String, datei: URL) async throws {
        var r = anfrage("api/hochladen", ["ort": ort, "pfad": pfad], methode: "PUT")
        r.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        let (daten, antwort) = try await session.upload(for: r, fromFile: datei)
        try pruefen(antwort, daten)
    }

    func ordnerAnlegen(ort: String, pfad: String) async throws { try await senden("api/ordner", ["ort": ort, "pfad": pfad]) }
    func loeschen(ort: String, pfad: String) async throws { try await senden("api/loeschen", ["ort": ort, "pfad": pfad]) }
    func umbenennen(ort: String, von: String, nach: String) async throws {
        try await senden("api/umbenennen", ["ort": ort, "von": von, "nach": nach])
    }
}
