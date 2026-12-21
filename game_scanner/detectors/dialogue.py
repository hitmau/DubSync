from game_scanner.core.inventory import ScanContext
from game_scanner.core.models import LayerFinding
from game_scanner.detectors.common import evidence_from_tokens, no_evidence


TOKENS = ("articy", "dialoguefragment", "externalid", "shortid", "dialogueid", "subtitleid",
          "yarnspinner", "yarnproject", "inkle", "inkruntime", "inkstory")


def detect(context: ScanContext) -> LayerFinding:
    evidence = evidence_from_tokens(context, TOKENS, "binary_string",
                                    "Identificador narrativo encontrado como string em arquivo do jogo.")
    matches = {match.casefold() for item in evidence for match in item.matches}
    if evidence:
        strong = "dialoguefragment" in matches and ("externalid" in matches or "shortid" in matches)
        vendor = "articy" in matches
        known_framework = any(token in matches for token in ("yarnspinner", "yarnproject", "inkle", "inkruntime", "inkstory"))
        generic_only = not (strong or vendor or known_framework)
        if vendor:
            summary = "Assinatura Articy encontrada; falta confirmar uma fala ao vivo."
        elif strong:
            summary = "Estrutura DialogueFragment e identificador encontrados; falta confirmar o ID em runtime."
        elif known_framework:
            summary = "Assinatura de sistema narrativo encontrada; falta confirmar como as falas são expostas."
        else:
            summary = "Só apareceu um termo genérico de diálogo; ele pode não representar uma fala do jogo."
        return LayerFinding("dialogue", "Diálogo / Narrativa", "detected" if not generic_only else "probable",
                            "high" if not generic_only else "low", 92 if not generic_only else 42,
                            summary, evidence,
                            ["IDs encontrados em arquivos não provam que o jogo os exponha durante a fala.",
                             "Termos genéricos como ExternalId ou DialogueId também podem pertencer a bibliotecas auxiliares.",
                             "Acesso e estabilidade do gatilho precisam de observação em runtime."], True)
    return no_evidence("dialogue", "Diálogo / Narrativa", "Sistema de diálogo não identificado.",
                       ["Nenhum nome conhecido de sistema narrativo ou chave de fala apareceu nos arquivos amostrados.",
                        "Strings ofuscadas ou em pacotes não amostrados podem não aparecer."])
