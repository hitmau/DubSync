from game_scanner.core.inventory import ScanContext
from game_scanner.core.models import LayerFinding
from game_scanner.detectors.common import evidence_from_files, evidence_from_tokens, no_evidence


TOKENS = ("fmod", "fmodstudio", "wwise", "aksoundengine", "audiokinetic")
AUDIO_SUFFIXES = {".ogg", ".wav", ".mp3", ".flac", ".opus", ".m4a", ".aac"}


def detect(context: ScanContext) -> LayerFinding:
    names = [item for item in context.files if any(token in item.name.casefold()
             for token in ("fmod", "wwise", "audiokinetic", "soundengine"))]
    banks = [item for item in context.files if item.suffix in {".bank", ".bnk", ".wem", ".pck"}
             and any(word in item.relative_path.casefold() for word in ("audio", "sound", "streamingassets", "wwise", "fmod"))]
    standalone = [item for item in context.files if item.suffix in AUDIO_SUFFIXES]
    tokens = evidence_from_tokens(context, TOKENS, "binary_string", "Assinatura de middleware de áudio.")
    # Keep a few standalone clips first so the UI can offer a safe preview even
    # when the same game also uses FMOD/Wwise banks.
    evidence = evidence_from_files(standalone, "audio_file", "Áudio isolado disponível para prévia.", limit=12)
    evidence += evidence_from_files(names, "file", "Biblioteca com nome de middleware.", limit=6)
    evidence += evidence_from_files(banks, "audio_bank", "Banco ou mídia de áudio encontrado.", limit=12)
    evidence += tokens[:8]
    if evidence:
        all_text = " ".join(item.description + " " + " ".join(item.matches) + " " + item.path for item in evidence).casefold()
        technologies = [label for needle, label in (("fmod", "FMOD"), ("wwise", "Wwise")) if needle in all_text]
        summary = f"{' / '.join(technologies)} detectado." if technologies else "Arquivos/bancos de áudio encontrados."
        if banks:
            summary += f" {len(banks)} bancos empacotados."
        if standalone:
            summary += f" {len(standalone)} clipes isolados disponíveis para ouvir."
        status = "detected" if technologies else "probable"
        details = ["Bancos de FMOD/Wwise são contêineres; não representam um clipe por arquivo.",
                   "O scanner não extrai nem altera o conteúdo dos bancos."]
        if standalone:
            details.insert(0, f"Arquivos de áudio independentes encontrados: {len(standalone)}.")
        elif banks:
            details.insert(0, "Não encontrei clipes de áudio independentes para pré-ouvir nesta instalação.")
        return LayerFinding("audio", "Áudio", status, "high" if technologies else "medium",
                            90 if technologies else 68, summary, evidence[:40], details, False)
    if standalone:
        return LayerFinding("audio", "Áudio", "probable", "low", 45,
                            f"{len(standalone)} clipes de áudio isolados encontrados; middleware não identificado.",
                            evidence_from_files(standalone, "audio_file", "Áudio isolado disponível para prévia.", limit=12),
                            ["Arquivos de áudio isolados podem ser pré-ouvidos sem extrair bancos."], False)
    return no_evidence("audio", "Áudio", "Tecnologia de áudio não identificada.",
                       ["Nenhum middleware ou formato de áudio conhecido foi localizado na varredura."])

