from game_scanner.core.inventory import ScanContext
from game_scanner.core.models import LayerFinding
from game_scanner.detectors.common import evidence_from_files, evidence_from_tokens, no_evidence


TOKENS = ("subtitle", "subtitlesmanager", "currentlineduration", "localization",
          "localisation", "stringtable", "localizedtext", "initline", "releaseline")
PATH_HINTS = ("subtitle", "localization", "localisation", "locale", "language", "stringtable")


def detect(context: ScanContext) -> LayerFinding:
    file_hits = context.matching_files(*PATH_HINTS)
    locale_tables = [item for item in file_hits if item.suffix == ".bundle"
                     and any(word in item.relative_path.casefold()
                             for word in ("localization", "localisation", "locale", "language"))]
    token_hits = evidence_from_tokens(context, TOKENS, "binary_string",
                                      "Nome de legenda/localização encontrado em conteúdo estático.")
    evidence = evidence_from_files(file_hits, "path", "Nome do caminho sugere texto ou localização.") + token_hits
    if evidence:
        has_manager = any("subtitlesmanager" in m.casefold() or "currentlineduration" in m.casefold()
                          for item in evidence for m in item.matches)
        if locale_tables:
            summary = (f"{len(locale_tables)} pacotes de idioma encontrados; as frases ainda estão empacotadas."
                       if not has_manager else
                       f"Sistema de legendas e {len(locale_tables)} pacotes de idioma encontrados.")
        else:
            summary = ("Componentes de legenda/localização encontrados; confirme o texto em runtime."
                       if has_manager else "Pistas de idioma encontradas; ainda sem exemplos de legenda extraídos.")
        details = ["O scan reconhece arquivos e nomes de componentes; não extrai texto de bundles Unity.",
                   "Exemplos de frases aparecem aqui depois que forem capturados na janela do jogo."]
        return LayerFinding("localization", "Legendas / Localização", "detected" if has_manager else "probable",
                            "high" if has_manager else "medium", 88 if has_manager else 70,
                            summary,
                            evidence[:16],
                            details + ["O texto e o tempo de duração podem depender da cena e do idioma ativo.",
                                       "A troca de legenda precisa ser confirmada com o jogo em execução."], True)
    return no_evidence("localization", "Legendas / Localização", "Sistema de legendas não localizado.",
                       ["Nenhum caminho ou nome de classe conhecido apareceu na amostra estática."])

