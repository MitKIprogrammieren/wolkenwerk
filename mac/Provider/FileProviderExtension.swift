import FileProvider
import UniformTypeIdentifiers
import os

private let log = Logger(subsystem: "de.mitkiprogrammieren.wolkenwerk", category: "Provider")

/// Finder-Erweiterung: liefert Ordner und Dateien der NAS „auf Abruf“ (wie iCloud Drive).
final class FileProviderExtension: NSObject, NSFileProviderReplicatedExtension {
    let domain: NSFileProviderDomain
    let katalog = Katalog()

    required init(domain: NSFileProviderDomain) {
        self.domain = domain
        super.init()
    }

    func invalidate() {}

    // MARK: Einträge

    func item(for identifier: NSFileProviderItemIdentifier, request: NSFileProviderRequest,
              completionHandler: @escaping (NSFileProviderItem?, Error?) -> Void) -> Progress {
        Task {
            do { completionHandler(try await katalog.item(identifier), nil) }
            catch { completionHandler(nil, providerFehler(error)) }
        }
        return Progress()
    }

    func enumerator(for containerItemIdentifier: NSFileProviderItemIdentifier,
                    request: NSFileProviderRequest) throws -> NSFileProviderEnumerator {
        Aufzaehler(id: containerItemIdentifier, katalog: katalog)
    }

    // MARK: Datei laden

    func fetchContents(for itemIdentifier: NSFileProviderItemIdentifier, version requestedVersion: NSFileProviderItemVersion?,
                       request: NSFileProviderRequest,
                       completionHandler: @escaping (URL?, NSFileProviderItem?, Error?) -> Void) -> Progress {
        let fortschritt = Progress(totalUnitCount: 1)
        Task {
            do {
                guard case .ort(let oid, let pfad) = Kennung(itemIdentifier) else { throw NSFileProviderError(.noSuchItem) }
                let item = try await katalog.item(itemIdentifier)
                let datei = try await katalog.server.laden(ort: oid, pfad: pfad)
                fortschritt.completedUnitCount = 1
                completionHandler(datei, item, nil)
            } catch {
                log.error("Laden fehlgeschlagen: \(error.localizedDescription, privacy: .public)")
                completionHandler(nil, nil, providerFehler(error))
            }
        }
        return fortschritt
    }

    // MARK: Neu anlegen

    private func zielPfad(eltern: NSFileProviderItemIdentifier, name: String) async throws -> (Ort, String) {
        guard case .ort(let oid, let ordner) = Kennung(eltern) else {
            throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError,
                          userInfo: [NSLocalizedDescriptionKey: "Bitte in einen Speicherort legen"])
        }
        let o = try await katalog.ort(oid)
        if o.nurLesen {
            throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError,
                          userInfo: [NSLocalizedDescriptionKey: "\(o.name) ist schreibgeschützt"])
        }
        return (o, ordner.isEmpty ? name : "\(ordner)/\(name)")
    }

    static func unwichtig(_ name: String) -> Bool {
        name == ".DS_Store" || name.hasPrefix("._") || name == ".localized"
    }

    func createItem(basedOn itemTemplate: NSFileProviderItem, fields: NSFileProviderItemFields, contents url: URL?,
                    options: NSFileProviderCreateItemOptions = [], request: NSFileProviderRequest,
                    completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void) -> Progress {
        Task {
            do {
                let (o, pfad) = try await zielPfad(eltern: itemTemplate.parentItemIdentifier, name: itemTemplate.filename)
                let ordner = itemTemplate.contentType?.conforms(to: .folder) ?? false
                let id = Kennung.ortId(o.id, pfad)
                if Self.unwichtig(itemTemplate.filename) {
                    // Finder-Hilfsdateien nicht auf die NAS schreiben
                    completionHandler(Item(id: id, eltern: itemTemplate.parentItemIdentifier, name: itemTemplate.filename,
                                           ordner: false, art: .normal(nurLesen: false)), [], false, nil)
                    return
                }
                var groesse: Int64 = 0
                if ordner {
                    try await katalog.server.ordnerAnlegen(ort: o.id, pfad: pfad)
                } else {
                    let quelle = try url ?? leereDatei()
                    groesse = (try? FileManager.default.attributesOfItem(atPath: quelle.path)[.size] as? Int64) ?? 0
                    try await katalog.server.hochladen(ort: o.id, pfad: pfad, datei: quelle)
                }
                let item = Item(id: id, eltern: itemTemplate.parentItemIdentifier, name: itemTemplate.filename,
                                ordner: ordner, groesse: groesse,
                                geaendert: itemTemplate.contentModificationDate.flatMap { $0 } ?? Date(),
                                art: .normal(nurLesen: false))
                completionHandler(item, [], false, nil)
            } catch {
                log.error("Anlegen fehlgeschlagen: \(error.localizedDescription, privacy: .public)")
                completionHandler(nil, [], false, providerFehler(error))
            }
        }
        return Progress()
    }

    private func leereDatei() throws -> URL {
        let u = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try Data().write(to: u)
        return u
    }

    // MARK: Ändern (Inhalt, Umbenennen, Verschieben)

    func modifyItem(_ item: NSFileProviderItem, baseVersion version: NSFileProviderItemVersion,
                    changedFields: NSFileProviderItemFields, contents newContents: URL?,
                    options: NSFileProviderModifyItemOptions = [], request: NSFileProviderRequest,
                    completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void) -> Progress {
        Task {
            do {
                guard case .ort(let oid, let alterPfad) = Kennung(item.itemIdentifier) else {
                    throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError,
                                  userInfo: [NSLocalizedDescriptionKey: "NAS und Speicherorte lassen sich nur in Wolkenwerk ändern"])
                }
                var pfad = alterPfad
                if changedFields.contains(.filename) || changedFields.contains(.parentItemIdentifier) {
                    let (zielOrt, neuerPfad) = try await zielPfad(eltern: item.parentItemIdentifier, name: item.filename)
                    guard zielOrt.id == oid else {
                        throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError,
                                      userInfo: [NSLocalizedDescriptionKey: "Verschieben zwischen Speicherorten bitte per Kopieren"])
                    }
                    if neuerPfad != alterPfad {
                        try await katalog.server.umbenennen(ort: oid, von: alterPfad, nach: neuerPfad)
                        pfad = neuerPfad
                    }
                }
                var groesse = (item.documentSize ?? nil)?.int64Value ?? 0
                if changedFields.contains(.contents), let neu = newContents,
                   !Self.unwichtig(item.filename) {
                    groesse = (try? FileManager.default.attributesOfItem(atPath: neu.path)[.size] as? Int64) ?? groesse
                    try await katalog.server.hochladen(ort: oid, pfad: pfad, datei: neu)
                }
                let o = try await katalog.ort(oid)
                // Die Kennung bleibt dieselbe; beim nächsten Einlesen des Ordners gleicht der Finder ab.
                let ergebnis = Item(id: item.itemIdentifier, eltern: item.parentItemIdentifier, name: item.filename,
                                    ordner: item.contentType?.conforms(to: .folder) ?? false, groesse: groesse,
                                    geaendert: (item.contentModificationDate ?? nil) ?? Date(),
                                    art: .normal(nurLesen: o.nurLesen))
                completionHandler(ergebnis, [], false, nil)
            } catch {
                log.error("Ändern fehlgeschlagen: \(error.localizedDescription, privacy: .public)")
                completionHandler(nil, [], false, providerFehler(error))
            }
        }
        return Progress()
    }

    // MARK: Löschen (auf der NAS in den Wolkenwerk-Papierkorb)

    func deleteItem(identifier: NSFileProviderItemIdentifier, baseVersion version: NSFileProviderItemVersion,
                    options: NSFileProviderDeleteItemOptions = [], request: NSFileProviderRequest,
                    completionHandler: @escaping (Error?) -> Void) -> Progress {
        Task {
            do {
                guard case .ort(let oid, let pfad) = Kennung(identifier) else {
                    throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError, userInfo: nil)
                }
                let o = try await katalog.ort(oid)
                if await katalog.istWurzel(o, pfad) || o.nurLesen {
                    throw NSError(domain: NSCocoaErrorDomain, code: NSFileWriteNoPermissionError,
                                  userInfo: [NSLocalizedDescriptionKey: "Hier kann nichts gelöscht werden"])
                }
                if !Self.unwichtig((pfad as NSString).lastPathComponent) {
                    try await katalog.server.loeschen(ort: oid, pfad: pfad)
                }
                completionHandler(nil)
            } catch let f as ServerFehler where f.status == 404 {
                completionHandler(nil)
            } catch {
                completionHandler(providerFehler(error))
            }
        }
        return Progress()
    }
}

/// Zählt den Inhalt eines Ordners auf. Änderungen holt der Finder, indem er bei
/// „Anker abgelaufen“ den Ordner neu einliest.
final class Aufzaehler: NSObject, NSFileProviderEnumerator {
    let id: NSFileProviderItemIdentifier
    let katalog: Katalog

    init(id: NSFileProviderItemIdentifier, katalog: Katalog) {
        self.id = id
        self.katalog = katalog
    }

    func invalidate() {}

    func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
        if id == .workingSet {
            observer.finishEnumerating(upTo: nil)
            return
        }
        Task {
            do {
                observer.didEnumerate(try await katalog.kinder(id))
                observer.finishEnumerating(upTo: nil)
            } catch {
                observer.finishEnumeratingWithError(providerFehler(error))
            }
        }
    }

    func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
        if id == .workingSet {
            observer.finishEnumeratingChanges(upTo: anchor, moreComing: false)
        } else {
            observer.finishEnumeratingWithError(NSFileProviderError(.syncAnchorExpired))
        }
    }

    func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
        completionHandler(NSFileProviderSyncAnchor(Data("\(Date().timeIntervalSince1970)".utf8)))
    }
}
