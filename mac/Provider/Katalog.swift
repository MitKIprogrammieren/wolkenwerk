import FileProvider
import UniformTypeIdentifiers

/// Aufbau im Finder:  Wolkenwerk / <NAS> / <Speicherort oder Freigabe> / …
///
/// Kennungen:
///   .rootContainer        Wolkenwerk selbst
///   "nas:<Name>"          ein NAS-Ordner
///   "o:<OrtId>|<Pfad>"    alles innerhalb eines Speicherorts (Pfad leer = Speicherort selbst)
enum Kennung {
    case wurzel
    case nas(String)
    case ort(String, String)

    init(_ id: NSFileProviderItemIdentifier) {
        let s = id.rawValue
        if id == .rootContainer { self = .wurzel }
        else if s.hasPrefix("nas:") { self = .nas(String(s.dropFirst(4))) }
        else if s.hasPrefix("o:"), let strich = s.firstIndex(of: "|") {
            self = .ort(String(s[s.index(s.startIndex, offsetBy: 2)..<strich]), String(s[s.index(after: strich)...]))
        } else { self = .wurzel }
    }

    static func nasId(_ name: String) -> NSFileProviderItemIdentifier { .init("nas:" + name) }
    static func ortId(_ ort: String, _ pfad: String) -> NSFileProviderItemIdentifier { .init("o:\(ort)|\(pfad)") }
}

final class Item: NSObject, NSFileProviderItem {
    let itemIdentifier: NSFileProviderItemIdentifier
    let parentItemIdentifier: NSFileProviderItemIdentifier
    let filename: String
    let ordner: Bool
    let groesse: Int64
    let geaendert: Date
    let art: Art

    enum Art { case virtuell, ortWurzel(nurLesen: Bool), normal(nurLesen: Bool) }

    init(id: NSFileProviderItemIdentifier, eltern: NSFileProviderItemIdentifier, name: String,
         ordner: Bool, groesse: Int64 = 0, geaendert: Date = Date(), art: Art) {
        itemIdentifier = id
        parentItemIdentifier = eltern
        filename = name
        self.ordner = ordner
        self.groesse = groesse
        self.geaendert = geaendert
        self.art = art
    }

    var contentType: UTType {
        ordner ? .folder : (UTType(filenameExtension: (filename as NSString).pathExtension) ?? .data)
    }
    var documentSize: NSNumber? { ordner ? nil : NSNumber(value: groesse) }
    var contentModificationDate: Date? { geaendert }
    var creationDate: Date? { geaendert }

    var capabilities: NSFileProviderItemCapabilities {
        switch art {
        case .virtuell:
            return [.allowsReading, .allowsContentEnumerating]
        case .ortWurzel(let nurLesen):
            return nurLesen ? [.allowsReading, .allowsContentEnumerating]
                            : [.allowsReading, .allowsContentEnumerating, .allowsAddingSubItems]
        case .normal(let nurLesen):
            if nurLesen { return [.allowsReading, .allowsContentEnumerating] }
            return [.allowsReading, .allowsWriting, .allowsRenaming, .allowsReparenting, .allowsDeleting,
                    .allowsContentEnumerating, .allowsAddingSubItems]
        }
    }

    var itemVersion: NSFileProviderItemVersion {
        let v = Data("\(Int64(geaendert.timeIntervalSince1970 * 1000))-\(groesse)".utf8)
        return NSFileProviderItemVersion(contentVersion: v, metadataVersion: v)
    }
}

/// Liest Speicherorte und Ordner vom Server und baut daraus Finder-Einträge.
actor Katalog {
    let server = Server()
    private var orte: [Ort] = []
    private var stand = Date.distantPast

    func alleOrte() async throws -> [Ort] {
        if Date().timeIntervalSince(stand) > 30 || orte.isEmpty {
            orte = try await server.orte()
            stand = Date()
        }
        return orte
    }

    func ort(_ id: String) async throws -> Ort {
        if let o = try await alleOrte().first(where: { $0.id == id }) { return o }
        throw NSFileProviderError(.noSuchItem)
    }

    /// Eltern-Kennung eines Pfads in einem Speicherort.
    func eltern(_ o: Ort, _ pfad: String) -> NSFileProviderItemIdentifier {
        if pfad.isEmpty { return Kennung.nasId(o.nasName) }
        if let schnitt = pfad.lastIndex(of: "/") { return Kennung.ortId(o.id, String(pfad[..<schnitt])) }
        return o.ganzeNas ? Kennung.nasId(o.nasName) : Kennung.ortId(o.id, "")
    }

    /// Ist das der oberste Ordner eines Speicherorts (oder eine Freigabe einer ganzen NAS)?
    func istWurzel(_ o: Ort, _ pfad: String) -> Bool {
        pfad.isEmpty || (o.ganzeNas && !pfad.contains("/"))
    }

    func item(_ id: NSFileProviderItemIdentifier) async throws -> NSFileProviderItem {
        switch Kennung(id) {
        case .wurzel:
            return Item(id: .rootContainer, eltern: .rootContainer, name: "Wolkenwerk", ordner: true, art: .virtuell)
        case .nas(let name):
            return Item(id: id, eltern: .rootContainer, name: name, ordner: true, art: .virtuell)
        case .ort(let oid, let pfad):
            let o = try await ort(oid)
            if istWurzel(o, pfad) {
                let name = pfad.isEmpty ? o.name : pfad
                return Item(id: id, eltern: eltern(o, pfad), name: name, ordner: true, art: .ortWurzel(nurLesen: o.nurLesen))
            }
            let ordner = pfad.lastIndex(of: "/").map { String(pfad[..<$0]) } ?? ""
            let name = (pfad as NSString).lastPathComponent
            guard let e = try await server.liste(ort: oid, pfad: ordner).first(where: { $0.name == name }) else {
                throw NSFileProviderError(.noSuchItem)
            }
            return eintragItem(o, ordner, e)
        }
    }

    func eintragItem(_ o: Ort, _ ordner: String, _ e: Eintrag) -> Item {
        let pfad = ordner.isEmpty ? e.name : "\(ordner)/\(e.name)"
        return Item(id: Kennung.ortId(o.id, pfad), eltern: eltern(o, pfad), name: e.name, ordner: e.ordner,
                    groesse: e.groesse, geaendert: Date(timeIntervalSince1970: e.geaendert),
                    art: istWurzel(o, pfad) ? .ortWurzel(nurLesen: o.nurLesen) : .normal(nurLesen: o.nurLesen))
    }

    func kinder(_ id: NSFileProviderItemIdentifier) async throws -> [NSFileProviderItem] {
        switch Kennung(id) {
        case .wurzel:
            var gesehen = Set<String>()
            return try await alleOrte().compactMap { o in
                gesehen.insert(o.nasName).inserted
                    ? Item(id: Kennung.nasId(o.nasName), eltern: .rootContainer, name: o.nasName, ordner: true, art: .virtuell)
                    : nil
            }
        case .nas(let nas):
            let aufNas = try await alleOrte().filter { $0.nasName == nas }
            var liste: [NSFileProviderItem] = aufNas.filter { !$0.ganzeNas }.map {
                Item(id: Kennung.ortId($0.id, ""), eltern: Kennung.nasId(nas), name: $0.name, ordner: true,
                     art: .ortWurzel(nurLesen: $0.nurLesen))
            }
            var namen = Set(liste.map { $0.filename.lowercased() })
            for g in aufNas where g.ganzeNas {
                for f in try await server.liste(ort: g.id, pfad: "") where namen.insert(f.name.lowercased()).inserted {
                    liste.append(eintragItem(g, "", f))
                }
            }
            return liste
        case .ort(let oid, let pfad):
            let o = try await ort(oid)
            return try await server.liste(ort: oid, pfad: pfad).map { eintragItem(o, pfad, $0) }
        }
    }
}

func providerFehler(_ e: Error) -> Error {
    if let f = e as? ServerFehler {
        switch f.status {
        case 404: return NSFileProviderError(.noSuchItem)
        case 401: return NSFileProviderError(.notAuthenticated)
        case 403: return NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError,
                                 userInfo: [NSLocalizedDescriptionKey: f.text])
        default: return NSError(domain: NSCocoaErrorDomain, code: NSFileWriteUnknownError,
                                userInfo: [NSLocalizedDescriptionKey: f.text])
        }
    }
    if (e as NSError).domain == NSURLErrorDomain { return NSFileProviderError(.serverUnreachable) }
    return e
}
