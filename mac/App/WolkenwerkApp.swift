import SwiftUI
import FileProvider
import AppKit

/// Farben im SchichtLohn-/Werke-Stil.
enum Stil {
    static let hintergrund = Color(red: 0x23 / 255, green: 0x23 / 255, blue: 0x26 / 255)
    static let flaeche = Color(red: 0x2c / 255, green: 0x2c / 255, blue: 0x30 / 255)
    static let flaeche2 = Color(red: 0x38 / 255, green: 0x38 / 255, blue: 0x3d / 255)
    static let grau = Color(red: 0xa7 / 255, green: 0xa7 / 255, blue: 0xae / 255)
    static let gruen = Color(red: 0x00 / 255, green: 0xae / 255, blue: 0x42 / 255)
    static let hellgruen = Color(red: 0x19 / 255, green: 0xd3 / 255, blue: 0x6b / 255)
}

@main
struct WolkenwerkApp: App {
    @StateObject private var modell = Modell()

    var body: some Scene {
        MenuBarExtra {
            MenueAnsicht().environmentObject(modell)
        } label: {
            Image("Menueleiste")
        }
        .menuBarExtraStyle(.window)
    }
}

@MainActor
final class Modell: ObservableObject {
    @Published var zustand = "Startet …"
    @Published var zusammenfassung = ""
    @Published var verbunden = false

    static let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier("wolkenwerk"), displayName: "Wolkenwerk")
    private var einrichtung: NSWindow?
    private var takt: Timer?

    init() {
        if Einstellungen.eingerichtet {
            Task { await starten() }
        } else {
            DispatchQueue.main.async { self.einrichtenZeigen() }
        }
        takt = Timer.scheduledTimer(withTimeInterval: 15 * 60, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.neuLaden(still: true) }
        }
    }

    func starten() async {
        zustand = "Verbinde …"
        do {
            try await NSFileProviderManager.add(Self.domain)
            let orte = try await Server().orte()
            let nas = Set(orte.map(\.nasName)).count
            zusammenfassung = "\(nas) NAS · \(orte.count) Speicherorte"
            zustand = "Aktuell"
            verbunden = true
        } catch {
            zustand = "Fehler: \(error.localizedDescription)"
            verbunden = false
        }
    }

    func ordnerOeffnen() {
        guard let m = NSFileProviderManager(for: Self.domain) else { return }
        m.getUserVisibleURL(for: .rootContainer) { url, _ in
            if let url { DispatchQueue.main.async { NSWorkspace.shared.open(url) } }
        }
    }

    func browserOeffnen() {
        if let u = URL(string: Einstellungen.server) { NSWorkspace.shared.open(u) }
    }

    func neuLaden(still: Bool = false) {
        guard let m = NSFileProviderManager(for: Self.domain) else { return }
        if !still { zustand = "Lädt neu …" }
        m.reimportItems(below: .rootContainer) { fehler in
            Task { @MainActor in
                if let fehler { self.zustand = "Fehler: \(fehler.localizedDescription)" }
                else { await self.starten() }
            }
        }
    }

    func abmelden() {
        NSFileProviderManager.remove(Self.domain) { _ in }
        Einstellungen.eingerichtet = false
        NSApp.terminate(nil)
    }

    func einrichtenZeigen() {
        if einrichtung == nil {
            let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 440, height: 320),
                             styleMask: [.titled, .closable], backing: .buffered, defer: false)
            w.title = "Wolkenwerk einrichten"
            w.isReleasedWhenClosed = false
            w.contentView = NSHostingView(rootView: EinrichtenAnsicht(fertig: { [weak self] in
                self?.einrichtung?.close()
                Task { await self?.starten() }
            }))
            w.center()
            einrichtung = w
        }
        NSApp.activate(ignoringOtherApps: true)
        einrichtung?.makeKeyAndOrderFront(nil)
    }
}

struct MenueAnsicht: View {
    @EnvironmentObject var modell: Modell

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 10) {
                Image("Logo").resizable().frame(width: 30, height: 30)
                Text("Wolkenwerk").font(.system(size: 15, weight: .semibold))
                Spacer()
                Text(modell.zustand == "Aktuell" ? "Alles aktuell" : modell.zustand)
                    .font(.system(size: 11))
                    .lineLimit(2)
                    .padding(.horizontal, 7).padding(.vertical, 2)
                    .background(RoundedRectangle(cornerRadius: 6).fill(modell.verbunden ? Stil.gruen.opacity(0.18) : Stil.flaeche2))
                    .foregroundColor(modell.verbunden ? Stil.hellgruen : Stil.grau)
            }
            if !modell.zusammenfassung.isEmpty {
                Label(modell.zusammenfassung, systemImage: "externaldrive.connected.to.line.below")
                    .font(.system(size: 12)).foregroundColor(Stil.grau)
            }
            HStack(spacing: 8) {
                Button { modell.ordnerOeffnen() } label: { Label("Im Finder", systemImage: "folder") }
                    .buttonStyle(Knopf())
                Button { modell.browserOeffnen() } label: { Label("Im Browser", systemImage: "globe") }
                    .buttonStyle(Knopf(haupt: true))
            }
            Divider()
            HStack {
                Button("Neu laden") { modell.neuLaden() }
                Button("Einstellungen …") { modell.einrichtenZeigen() }
                Spacer()
                Menu {
                    Button("Aus dem Finder entfernen") { modell.abmelden() }
                    Button("Beenden") { NSApp.terminate(nil) }
                } label: { Image(systemName: "ellipsis.circle") }
                .menuStyle(.borderlessButton).frame(width: 30)
            }
            .buttonStyle(.borderless).font(.system(size: 12)).foregroundColor(Stil.grau)
        }
        .padding(14)
        .frame(width: 320)
        .background(Stil.flaeche)
        .foregroundColor(.white)
        .preferredColorScheme(.dark)
    }
}

struct Knopf: ButtonStyle {
    var haupt = false
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 12, weight: .medium))
            .frame(maxWidth: .infinity)
            .padding(.vertical, 7)
            .background(RoundedRectangle(cornerRadius: 8).fill(haupt ? Stil.gruen : Stil.flaeche2))
            .foregroundColor(.white)
            .opacity(configuration.isPressed ? 0.8 : 1)
    }
}

struct EinrichtenAnsicht: View {
    var fertig: () -> Void
    @State private var server = Einstellungen.server
    @State private var passwort = Einstellungen.passwort

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 12) {
                Image("Logo").resizable().frame(width: 46, height: 46)
                VStack(alignment: .leading, spacing: 2) {
                    Text("Wolkenwerk").font(.system(size: 20, weight: .semibold))
                    Text("Deine NAS im Finder – Dateien auf Abruf").font(.system(size: 12)).foregroundColor(Stil.grau)
                }
            }
            VStack(alignment: .leading, spacing: 4) {
                Text("Adresse des Wolkenwerk-Servers").font(.system(size: 11)).foregroundColor(Stil.grau)
                TextField("http://192.168.1.30:8070", text: $server).textFieldStyle(.roundedBorder)
            }
            VStack(alignment: .leading, spacing: 4) {
                Text("Passwort (nur nötig außerhalb des Heimnetzes)").font(.system(size: 11)).foregroundColor(Stil.grau)
                SecureField("", text: $passwort).textFieldStyle(.roundedBorder)
            }
            Spacer()
            HStack {
                Spacer()
                Button("Verbinden") {
                    Einstellungen.server = server.trimmingCharacters(in: .whitespaces)
                    Einstellungen.passwort = passwort
                    Einstellungen.eingerichtet = true
                    fertig()
                }
                .buttonStyle(Knopf(haupt: true)).frame(width: 140)
                .keyboardShortcut(.defaultAction)
            }
        }
        .padding(22)
        .frame(width: 440, height: 320)
        .background(Stil.hintergrund)
        .foregroundColor(.white)
        .preferredColorScheme(.dark)
    }
}
