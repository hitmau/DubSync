from __future__ import annotations

import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import tkinter as tk
import winreg
import zipfile
from pathlib import Path
from tkinter import filedialog, messagebox, ttk


APP_TITLE = "Instalador DubSync | Teardown PT-BR"
BACKUP_DIR = ".DubSync_PTBR_Backup"
PORTUGUESE_LABEL = "Portugu\u00eas (Brasil)"
SPANISH_TOKEN = b'"loc@UI_SPANISH"'
LANGUAGE_LABEL_BYTES = b'"Portugu\xc3\xaas (Brasil)"'
KEY_RE = re.compile(r'^("(?:\\.|[^"\\])*"|[^\s"]+)\s+', re.M)


def resource_path(name: str) -> Path:
    root = Path(getattr(sys, "_MEIPASS", Path(__file__).resolve().parent))
    return root / name


def payload_bytes(name: str) -> bytes:
    with zipfile.ZipFile(resource_path("payload.zip"), "r") as archive:
        return archive.read(name)


def fingerprint_keys(data: bytes) -> str:
    text = data.decode("utf-8-sig")
    keys = []
    for line in text.splitlines():
        if not line.strip():
            keys.append("")
            continue
        match = KEY_RE.match(line)
        if not match:
            raise ValueError("O catálogo de idioma contém uma linha inválida.")
        keys.append(match.group(1))
    return hashlib.sha256("\n".join(keys).encode("utf-8")).hexdigest()


def steam_roots() -> list[Path]:
    roots: list[Path] = []
    for env_name in ("ProgramFiles(x86)", "ProgramFiles", "LOCALAPPDATA"):
        base = os.environ.get(env_name)
        if base:
            roots.append(Path(base) / "Steam")
    registry_paths = (
        (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam"),
        (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam"),
        (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam"),
    )
    for hive, key_name in registry_paths:
        try:
            with winreg.OpenKey(hive, key_name) as key:
                for value_name in ("SteamPath", "InstallPath"):
                    try:
                        value, _ = winreg.QueryValueEx(key, value_name)
                        if value:
                            roots.append(Path(value))
                    except OSError:
                        pass
        except OSError:
            pass
    unique = []
    seen = set()
    for root in roots:
        normalized = os.path.normcase(os.path.abspath(root))
        if normalized not in seen:
            unique.append(root)
            seen.add(normalized)
    return unique


def steam_libraries() -> list[Path]:
    libraries: list[Path] = []
    for steam in steam_roots():
        libraries.append(steam)
        vdf = steam / "steamapps" / "libraryfolders.vdf"
        try:
            raw = vdf.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        for value in re.findall(r'"path"\s*"((?:\\.|[^"])*)"', raw):
            libraries.append(Path(value.replace("\\\\", "\\")))
        # Compatibility with older libraryfolders.vdf files.
        for value in re.findall(r'"\d+"\s*"([A-Za-z]:\\\\[^"\\]*(?:\\\\[^"\\]*)*)"', raw):
            libraries.append(Path(value.replace("\\\\", "\\")))
    unique = []
    seen = set()
    for library in libraries:
        normalized = os.path.normcase(os.path.abspath(library))
        if normalized not in seen:
            unique.append(library)
            seen.add(normalized)
    return unique


def find_game() -> Path | None:
    for library in steam_libraries():
        exe = library / "steamapps" / "common" / "Teardown" / "teardown.exe"
        if valid_game_exe(exe):
            return exe
    return None


def valid_game_exe(exe: Path) -> bool:
    return (
        exe.is_file()
        and exe.name.casefold() == "teardown.exe"
        and (exe.parent / "data" / "texts" / "strings_english.str").is_file()
        and (exe.parent / "data" / "ui" / "components" / "game_options_logic.lua").is_file()
    )


def game_is_running() -> bool:
    try:
        result = subprocess.run(
            ["tasklist", "/FI", "IMAGENAME eq teardown.exe", "/NH"],
            capture_output=True,
            text=True,
            timeout=5,
            check=False,
        )
        return "teardown.exe" in result.stdout.casefold()
    except (OSError, subprocess.SubprocessError):
        return False


def atomic_write(path: Path, content: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as handle:
        temporary = Path(handle.name)
        handle.write(content)
        handle.flush()
        os.fsync(handle.fileno())
    os.replace(temporary, path)


def set_language_option(install: bool) -> bool:
    options = Path(os.environ.get("LOCALAPPDATA", "")) / "Teardown" / "options.xml"
    if not options.is_file():
        return False
    backup = options.parent / "DubSync_PTBR_Backup" / "options.xml"
    raw = options.read_bytes()
    match = re.search(rb"<language\s+value=\"(\d+)\"\s*/>", raw)
    if not match:
        return False
    if install:
        if match.group(1) != b"2" and not backup.exists():
            backup.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(options, backup)
        updated = raw[: match.start(1)] + b"2" + raw[match.end(1) :]
        atomic_write(options, updated)
        return True
    if backup.is_file():
        shutil.copy2(backup, options)
        return True
    updated = raw[: match.start(1)] + b"2" + raw[match.end(1) :]
    atomic_write(options, updated)
    return True


class Installer(tk.Tk):
    def __init__(self) -> None:
        super().__init__()
        self.title(APP_TITLE)
        self.geometry("760x500")
        self.minsize(700, 470)
        self.resizable(False, False)
        self.configure(bg="#f2f5f9")
        self.style = ttk.Style(self)
        try:
            self.style.theme_use("vista")
        except tk.TclError:
            self.style.theme_use("clam")
        self.style.configure("Title.TLabel", font=("Segoe UI", 20, "bold"), foreground="#10233f")
        self.style.configure("Sub.TLabel", font=("Segoe UI", 10), foreground="#55657c")
        self.style.configure("Primary.TButton", font=("Segoe UI", 10, "bold"), padding=(18, 9))
        self.style.configure("TButton", font=("Segoe UI", 10), padding=(14, 8))
        self.style.configure("TLabel", font=("Segoe UI", 10))
        self.style.configure("TRadiobutton", font=("Segoe UI", 10))

        self.exe_var = tk.StringVar()
        self.mode_var = tk.StringVar(value="install")
        self.page = 0
        self.detected = find_game()
        if self.detected:
            self.exe_var.set(str(self.detected))
        self.container = ttk.Frame(self, padding=30)
        self.container.pack(fill="both", expand=True)
        self.header = ttk.Frame(self.container)
        self.header.pack(fill="x")
        ttk.Label(self.header, text="DubSync", style="Title.TLabel").pack(side="left")
        ttk.Label(self.header, text="TEARDOWN  /  PORTUGUÊS (BRASIL)", style="Sub.TLabel").pack(side="right", pady=10)
        ttk.Separator(self.container).pack(fill="x", pady=(18, 24))
        self.body = ttk.Frame(self.container)
        self.body.pack(fill="both", expand=True)
        self.footer = ttk.Frame(self.container)
        self.footer.pack(fill="x", side="bottom", pady=(18, 0))
        self.render()
        if not self.detected:
            self.after(350, self.browse_game)

    def render(self) -> None:
        for child in self.body.winfo_children():
            child.destroy()
        for child in self.footer.winfo_children():
            child.destroy()
        if self.page == 0:
            self.render_destination()
        elif self.page == 1:
            self.render_summary()
        else:
            self.render_finished()

    def render_destination(self) -> None:
        ttk.Label(self.body, text="Instalar tradução PT-BR", style="Title.TLabel").pack(anchor="w")
        ttk.Label(
            self.body,
            text="O instalador localiza o Teardown pela Steam e prepara os arquivos de idioma.",
            style="Sub.TLabel",
            wraplength=670,
        ).pack(anchor="w", pady=(8, 24))

        ttk.Radiobutton(
            self.body, text="Instalar Português (Brasil)", variable=self.mode_var, value="install"
        ).pack(anchor="w", pady=5)
        ttk.Radiobutton(
            self.body, text="Restaurar os arquivos originais do espanhol", variable=self.mode_var, value="restore"
        ).pack(anchor="w", pady=5)

        ttk.Label(self.body, text="Jogo encontrado / caminho do executável", style="Sub.TLabel").pack(anchor="w", pady=(24, 6))
        row = ttk.Frame(self.body)
        row.pack(fill="x")
        entry = ttk.Entry(row, textvariable=self.exe_var, font=("Segoe UI", 10))
        entry.pack(side="left", fill="x", expand=True, ipady=7)
        ttk.Button(row, text="Localizar teardown.exe…", command=self.browse_game).pack(side="left", padx=(10, 0))

        if self.detected:
            info = "Instalação Steam detectada automaticamente."
        else:
            info = "Não encontrei o jogo. Selecione teardown.exe para continuar."
        ttk.Label(self.body, text=info, style="Sub.TLabel").pack(anchor="w", pady=(10, 0))
        ttk.Label(
            self.body,
            text="Serão criadas cópias de segurança antes da instalação. O idioma ficará selecionado no jogo.",
            style="Sub.TLabel",
            wraplength=680,
        ).pack(anchor="w", pady=(26, 0))

        ttk.Button(self.footer, text="Cancelar", command=self.destroy).pack(side="right")
        ttk.Button(self.footer, text="Avançar", style="Primary.TButton", command=self.next_page).pack(side="right", padx=(0, 10))

    def render_summary(self) -> None:
        mode = self.mode_var.get()
        title = "Confirmar instalação" if mode == "install" else "Confirmar restauração"
        ttk.Label(self.body, text=title, style="Title.TLabel").pack(anchor="w")
        ttk.Label(self.body, text=self.exe_var.get(), style="Sub.TLabel", wraplength=680).pack(anchor="w", pady=(12, 22))
        if mode == "install":
            ttk.Label(self.body, text="O que será configurado", font=("Segoe UI", 11, "bold")).pack(anchor="w", pady=(0, 8))
            items = [
                "Catálogo de idioma do jogo base (Português do Brasil)",
                "Nome Português (Brasil) no menu Jogo > Idioma",
                "Seleção automática do idioma no perfil local do Teardown",
            ]
            if (Path(self.exe_var.get()).parent / "dlcs" / "folkrace" / "data" / "texts" / "strings_english.str").is_file():
                items.append("Catálogo da DLC Folkrace")
            else:
                items.append("DLC Folkrace não encontrada; apenas o jogo base será instalado")
            for item in items:
                ttk.Label(self.body, text="•  " + item, style="Sub.TLabel", wraplength=670).pack(anchor="w", pady=4)
            ttk.Label(self.body, text="Os arquivos anteriores serão guardados em .DubSync_PTBR_Backup.", style="Sub.TLabel").pack(anchor="w", pady=(20, 0))
        else:
            ttk.Label(self.body, text="Os arquivos originais de idioma serão restaurados a partir da cópia de segurança.", style="Sub.TLabel", wraplength=680).pack(anchor="w")
        ttk.Button(self.footer, text="Cancelar", command=self.destroy).pack(side="right")
        ttk.Button(self.footer, text="Instalar" if mode == "install" else "Restaurar", style="Primary.TButton", command=self.perform).pack(side="right", padx=(0, 10))
        ttk.Button(self.footer, text="Voltar", command=lambda: self.go(0)).pack(side="left")

    def render_finished(self) -> None:
        ttk.Label(self.body, text="Concluído", style="Title.TLabel").pack(anchor="w", pady=(5, 10))
        ttk.Label(self.body, text=getattr(self, "result_text", ""), style="Sub.TLabel", wraplength=680, justify="left").pack(anchor="w")
        ttk.Button(self.footer, text="Fechar", style="Primary.TButton", command=self.destroy).pack(side="right")

    def go(self, page: int) -> None:
        self.page = page
        self.render()

    def browse_game(self) -> None:
        initial = str(Path(self.exe_var.get()).parent) if self.exe_var.get() else str(Path.home())
        chosen = filedialog.askopenfilename(
            parent=self,
            title="Localize o executável do Teardown",
            initialdir=initial,
            filetypes=(("Teardown", "teardown.exe"), ("Executáveis", "*.exe")),
        )
        if chosen:
            self.exe_var.set(chosen)
            self.detected = None

    def get_game_root(self) -> Path | None:
        exe = Path(self.exe_var.get().strip().strip('"'))
        if valid_game_exe(exe):
            return exe.parent
        return None

    def next_page(self) -> None:
        root = self.get_game_root()
        if root is None:
            messagebox.showerror("Teardown não encontrado", "Selecione o arquivo teardown.exe dentro da pasta do jogo.", parent=self)
            self.browse_game()
            return
        self.page = 1
        self.render()

    def perform(self) -> None:
        root = self.get_game_root()
        if root is None:
            messagebox.showerror("Caminho inválido", "Selecione uma instalação válida do Teardown.", parent=self)
            self.go(0)
            return
        if game_is_running():
            messagebox.showwarning(
                "Feche o Teardown",
                "Salve e feche o jogo pela Steam antes de instalar ou restaurar. Depois, execute este instalador novamente.",
                parent=self,
            )
            return
        try:
            if self.mode_var.get() == "install":
                notes = install_translation(root)
                self.result_text = "Português (Brasil) foi instalado e selecionado.\n\n" + "\n".join(notes)
            else:
                notes = restore_translation(root)
                self.result_text = "Os arquivos originais foram restaurados.\n\n" + "\n".join(notes)
        except Exception as exc:
            messagebox.showerror("Não foi possível concluir", str(exc), parent=self)
            return
        self.page = 2
        self.render()


def install_translation(root: Path) -> list[str]:
    manifest = json.loads(payload_bytes("manifest.json").decode("utf-8"))
    base_source = root / "data" / "texts" / "strings_english.str"
    base_target = root / "data" / "texts" / "strings_spanish.str"
    base_translated = payload_bytes("base_ptbr.str")
    if fingerprint_keys(base_source.read_bytes()) != manifest["base_key_fingerprint"]:
        raise RuntimeError("Esta versão do Teardown usa outro catálogo. Nenhum arquivo foi alterado.")

    lua_path = root / "data" / "ui" / "components" / "game_options_logic.lua"
    lua_original = lua_path.read_bytes()
    lua_ptbr = lua_original
    if LANGUAGE_LABEL_BYTES not in lua_ptbr:
        if lua_ptbr.count(SPANISH_TOKEN) != 1:
            raise RuntimeError("Não encontrei o ponto seguro para nomear Português (Brasil) no menu. Nenhum arquivo foi alterado.")
        lua_ptbr = lua_ptbr.replace(SPANISH_TOKEN, LANGUAGE_LABEL_BYTES, 1)

    dlc_source = root / "dlcs" / "folkrace" / "data" / "texts" / "strings_english.str"
    dlc_target = root / "dlcs" / "folkrace" / "data" / "texts" / "strings_spanish.str"
    dlc_translated = None
    if dlc_source.is_file():
        if fingerprint_keys(dlc_source.read_bytes()) != manifest["folkrace_key_fingerprint"]:
            raise RuntimeError("A DLC Folkrace tem outra versão. Atualize o instalador antes de continuar; nenhum arquivo foi alterado.")
        dlc_translated = payload_bytes("folkrace_ptbr.str")

    backup_root = root / BACKUP_DIR
    backup_items = [
        (base_target, backup_root / "data" / "texts" / "strings_spanish.str", payload_bytes("base_spanish_original.str"), base_translated),
        (lua_path, backup_root / "data" / "ui" / "components" / "game_options_logic.lua", None, lua_ptbr),
    ]
    if dlc_translated is not None:
        backup_items.append((dlc_target, backup_root / "dlcs" / "folkrace" / "data" / "texts" / "strings_spanish.str", payload_bytes("folkrace_spanish_original.str"), dlc_translated))

    # Validate every output and make all backups before the first replacement.
    for source, backup, pristine, desired in backup_items:
        if not source.is_file():
            raise RuntimeError(f"Arquivo esperado não encontrado: {source}")
        if backup.exists():
            continue
        current = source.read_bytes()
        backup_value = pristine if pristine is not None and current == desired else current
        if source == lua_path and current == desired and LANGUAGE_LABEL_BYTES in current:
            backup_value = current.replace(LANGUAGE_LABEL_BYTES, SPANISH_TOKEN, 1)
        backup.parent.mkdir(parents=True, exist_ok=True)
        atomic_write(backup, backup_value)

    atomic_write(base_target, base_translated)
    atomic_write(lua_path, lua_ptbr)
    notes = ["Jogo base: 4.130 entradas instaladas."]
    if dlc_translated is not None:
        atomic_write(dlc_target, dlc_translated)
        notes.append("Folkrace: 713 entradas instaladas.")
    if set_language_option(True):
        notes.append("Idioma definido como Português (Brasil) no perfil do Teardown.")
    else:
        notes.append("Abra Jogo > Idioma e selecione Português (Brasil) na primeira execução.")
    return notes


def restore_translation(root: Path) -> list[str]:
    backup_root = root / BACKUP_DIR
    restores = [
        (backup_root / "data" / "texts" / "strings_spanish.str", root / "data" / "texts" / "strings_spanish.str"),
        (backup_root / "data" / "ui" / "components" / "game_options_logic.lua", root / "data" / "ui" / "components" / "game_options_logic.lua"),
        (backup_root / "dlcs" / "folkrace" / "data" / "texts" / "strings_spanish.str", root / "dlcs" / "folkrace" / "data" / "texts" / "strings_spanish.str"),
    ]
    required = [restores[0], restores[1]]
    if not all(source.is_file() for source, _ in required):
        raise RuntimeError("Não encontrei a cópia de segurança desta instalação. Nenhum arquivo foi alterado.")
    for source, target in restores:
        if source.is_file() and target.parent.is_dir():
            atomic_write(target, source.read_bytes())
    set_language_option(False)
    return ["O catálogo base e o menu foram restaurados.", "A DLC Folkrace foi restaurada quando estava instalada.", "A cópia de segurança foi mantida para permitir reinstalação."]


if __name__ == "__main__":
    app = Installer()
    app.mainloop()
