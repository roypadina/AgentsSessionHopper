import AppKit
import PadinaDesignSystem
import SessionHopperCore
import SwiftUI
import UniformTypeIdentifiers

struct ProfileFileActions: View {
    @ObservedObject var model: AppModel
    @State private var sheet: Sheet?
    @State private var pendingExport: ProfileFile.Export?
    @State private var busy = false
    @State private var canUndo = false
    @State private var problem: String?

    private struct UndoRefresh: Equatable {
        let config: HopperConfig
        let writing: Bool
    }

    private enum Sheet: Identifiable {
        case export(ProfileFile.Export), importing(ImportProfileSheet.Input), undo(ProfileImport.Undo)
        var id: String {
            switch self {
            case .export: return "export"
            case .importing: return "import"
            case .undo: return "undo"
            }
        }
    }

    var body: some View {
        HStack {
            Spacer()
            if busy { ProgressView().controlSize(.small).accessibilityLabel("Preparing the profile file") }
            Button("Export…", action: previewExport)
                .pdButton(small: true, tip: "Save a portable copy of your Claude profile list")
            Button("Import from File…", action: chooseFile)
                .pdButton(small: true, tip: "Preview a profile list from another computer")
            if canUndo {
                Button("Undo Import…", action: previewUndo)
                    .pdButton(small: true, tip: "Review what the latest import's undo will restore")
            }
        }
        .disabled(busy || sheet != nil || model.profileFileWriting)
        .sheet(item: $sheet, onDismiss: sheetClosed) { presented in
            switch presented {
            case .export(let export):
                ExportProfileSheet(file: export) {
                    pendingExport = export
                    sheet = nil
                }
            case .importing(let input):
                ImportProfileSheet(model: model, input: input)
            case .undo(let undo):
                UndoProfileImportSheet(model: model, plan: undo, cancel: { sheet = nil }, done: { sheet = nil })
            }
        }
        .alert("Profile File", isPresented: Binding(get: { problem != nil }, set: { if !$0 { problem = nil } })) {
            Button("OK", role: .cancel) {}
        } message: {
            if let problem { Text(verbatim: problem) }
        }
        .task(id: UndoRefresh(config: model.config, writing: model.profileFileWriting)) {
            guard !model.profileFileWriting else { return }
            let paths = model.env.paths
            let available = await Task.detached { ProfileImport.hasUndoBackup(paths) }.value
            if !Task.isCancelled { canUndo = available }
        }
    }

    private func previewExport() {
        guard !busy, sheet == nil else { return }
        busy = true
        let env = model.env
        Task {
            defer { busy = false }
            do {
                sheet = .export(try await Task.detached { try ProfileFile.export(env: env) }.value)
            } catch { problem = String(describing: error) }
        }
    }

    private func sheetClosed() {
        // Give the save panel its own turn after the preview sheet closes.
        guard let file = pendingExport else { return }
        pendingExport = nil
        busy = true
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.json]
        panel.nameFieldStringValue = ProfileFile.filename
        panel.canCreateDirectories = true
        panel.begin { response in
            Task { @MainActor in
                defer { busy = false }
                guard response == .OK, let url = panel.url else { return }
                // The panel already asked about replacing an existing file.
                do { try await Task.detached { try file.write(to: url, force: true) }.value }
                catch { problem = String(describing: error) }
            }
        }
    }

    private func chooseFile() {
        guard !busy, sheet == nil else { return }
        busy = true
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.json]
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        let env = model.env
        panel.begin { response in
            Task { @MainActor in
                defer { busy = false }
                guard response == .OK, let url = panel.url else { return }
                do {
                    let input = try await Task.detached {
                        let file = try ProfileFile.read(from: url)
                        let source = try ProfileImport.snapshot(env.paths)
                        let facts = ProfileImport.facts(for: file, in: source, env: env)
                        return ImportProfileSheet.Input(file: file, source: source, facts: facts)
                    }.value
                    sheet = .importing(input)
                } catch { problem = String(describing: error) }
            }
        }
    }

    private func previewUndo() {
        guard !busy, sheet == nil else { return }
        busy = true
        let env = model.env
        Task {
            defer { busy = false }
            do {
                if let undo = try await Task.detached(operation: { try ProfileImport.planUndo(env: env) }).value {
                    sheet = .undo(undo)
                } else {
                    canUndo = false
                    problem = "There is no profile import to undo."
                }
            } catch {
                problem = String(describing: error)
            }
        }
    }
}

struct ExportProfileSheet: View {
    let file: ProfileFile.Export
    let save: () -> Void
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        PDSetupSheet("Export Profiles", scrolls: true) {
            ProfileFileLines("In the file", file.included)
            ProfileFileLines("Not in the file", file.omitted)
        } buttons: {
            Button("Cancel") { dismiss() }.pdButton(tip: "Close the preview (Esc)").keyboardShortcut(.cancelAction)
            Button("Save…", action: save).pdButton(.filled, tip: "Choose where to save the file (↩)").keyboardShortcut(.defaultAction)
        }
        .profileSheet(height: 520)
    }
}

struct ImportProfileSheet: View {
    struct Input: Sendable {
        let file: ProfileFile
        let source: ProfileImport.Snapshot
        let facts: ProfileImport.Facts
    }
    @ObservedObject var model: AppModel
    let input: Input
    @Environment(\.dismiss) private var dismiss
    @State private var choices = ProfileImport.Choices()
    @State private var result: ProfileImport.Result?
    @State private var checking = false
    @State private var working = false
    @State private var problem: String?
    @State private var undo: ProfileImport.Undo?

    var body: some View {
        if let undo {
            UndoProfileImportSheet(model: model, plan: undo, cancel: { self.undo = nil }, done: { dismiss() })
        } else if let result {
            resultView(result)
        } else {
            preview(ProfileImport.plan(input.file, in: input.source, facts: input.facts, choices: choices, env: model.env))
        }
    }

    private func preview(_ plan: ProfileImport.Plan) -> some View {
        PDSetupSheet("Import Profiles", scrolls: true) {
            ProfileFileLines("Adds", plan.adds)
            ProfileFileLines("Changes", plan.changes)
            ProfileFileLines("Left out", plan.leftOut)
            ProfileFileLines("Stays", plan.stays)
            if !plan.hasChanges, plan.refusal == nil { Text("Nothing to import.") }
            PDGroup {
                PDToggle("Take over the settings too", isOn: $choices.settings)
                if plan.offersPaidUse { PDToggle("Allow paid extra usage as in the file", isOn: $choices.allowPaid) }
            }
            .disabled(working)
        } leading: {
            if let problem = problem ?? plan.refusal { PDProblem(problem) }
        } buttons: {
            Button("Cancel") { dismiss() }.pdButton(tip: "Close the preview (Esc)").keyboardShortcut(.cancelAction)
                .disabled(working)
            Button(working ? "Importing…" : "Import") { apply(plan) }
                .pdButton(.filled, tip: "Apply these changes (↩)").keyboardShortcut(.defaultAction)
                .disabled(working || model.profileFileWriting || !plan.hasChanges)
        }
        .interactiveDismissDisabled(working)
        .profileSheet(height: 520)
    }

    private func resultView(_ result: ProfileImport.Result) -> some View {
        PDSetupSheet("Import Complete", scrolls: true) {
            if !result.logins.isEmpty {
                PDGroup("Sign-ins") {
                    ForEach(result.logins, id: \.name) { login in
                        if let profile = model.config.profile(named: login.name) {
                            PDBlock {
                                HStack {
                                    Text(profile.displayName).fixedSize(horizontal: false, vertical: true)
                                    Spacer()
                                    if checking { Text("Checking…").foregroundStyle(Look.theme.secondaryInk) }
                                    else {
                                        if login.state != .signedIn {
                                            Text(login.state == .needsSignIn ? "Needs a sign-in" : "Sign-in not checked")
                                                .foregroundStyle(Look.theme.secondaryInk)
                                        }
                                        LoginBadge(model: model, profile: profile, importedState: login.state)
                                    }
                                }
                            }
                        }
                    }
                }
            } else {
                Text("Profile settings updated.")
            }
        } leading: {
            if let problem { PDProblem(problem) }
        } buttons: {
            Button("Undo Import", action: prepareUndo).pdButton(tip: "Review what will be restored").disabled(working)
            Button("Done") { dismiss() }.pdButton(.filled, tip: "Close the import result (↩ or Esc)")
                .keyboardShortcut(.defaultAction)
        }
        .onExitCommand { dismiss() }
        .profileSheet(height: 420)
    }

    private func apply(_ plan: ProfileImport.Plan) {
        guard !working, result == nil, plan.hasChanges else { return }
        working = true
        problem = nil
        Task {
            do {
                let applied = try await model.applyProfileFile(plan)
                checking = !applied.logins.isEmpty
                result = applied
                working = false
                if checking { result = await model.checkProfileFileLogins(applied) }
                checking = false
            } catch {
                problem = String(describing: error)
                working = false
            }
        }
    }

    private func prepareUndo() {
        guard !working else { return }
        working = true
        problem = nil
        let env = model.env
        Task {
            defer { working = false }
            do {
                undo = try await Task.detached { try ProfileImport.planUndo(env: env) }.value
                if undo == nil { problem = "There is no profile import to undo." }
            } catch { problem = String(describing: error) }
        }
    }
}

private struct UndoProfileImportSheet: View {
    @ObservedObject var model: AppModel
    let plan: ProfileImport.Undo
    let cancel: () -> Void
    let done: () -> Void
    @State private var working = false
    @State private var problem: String?
    @State private var restored = false

    var body: some View {
        PDSetupSheet(restored ? "Import Undone" : "Undo the Latest Import?", scrolls: true) {
            if restored, let problem { PDProblem(problem) }
            else { ProfileFileLines("", plan.sentences) }
        } leading: {
            if !restored, let problem { PDProblem(problem) }
        } buttons: {
            if restored {
                Button("Done", action: done).pdButton(.filled, tip: "Close the undo result (↩)").keyboardShortcut(.defaultAction)
            } else {
                Button("Cancel", action: cancel).pdButton(tip: "Keep the current settings (Esc)").keyboardShortcut(.cancelAction)
                    .disabled(working)
                Button(working ? "Restoring…" : "Undo Import") {
                    guard !working else { return }
                    working = true
                    problem = nil
                    Task {
                        defer { working = false }
                        do {
                            if let warning = try await model.undoProfileFile(plan) {
                                restored = true
                                problem = warning
                            } else { done() }
                        } catch { problem = String(describing: error) }
                    }
                }
                .pdButton(.filled, tip: "Restore the settings from before the import (↩)").keyboardShortcut(.defaultAction)
                .disabled(working || model.profileFileWriting)
            }
        }
        .interactiveDismissDisabled(working)
        .profileSheet(height: 400)
    }
}

private struct ProfileFileLines: View {
    let title: String
    let lines: [String]

    init(_ title: String, _ lines: [String]) { (self.title, self.lines) = (title, lines) }

    var body: some View {
        if !lines.isEmpty {
            PDGroup(title) {
                ForEach(lines.indices, id: \.self) { i in
                    PDBlock { Text(verbatim: lines[i]).fixedSize(horizontal: false, vertical: true) }
                }
            }
        }
    }
}

private extension View {
    func profileSheet(height: CGFloat) -> some View {
        let screen = NSApp?.keyWindow?.screen ?? NSScreen.main
        return frame(width: 460, height: min(height, (screen?.visibleFrame.height ?? 640) - 80)).windowLook()
    }
}
