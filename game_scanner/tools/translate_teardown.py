"""Create a reversible, machine translated Teardown language table.

Run with the isolated Argos Translate environment documented in the project.
This tool only writes into the supplied output directory.
"""

from __future__ import annotations

import argparse
import json
import re
from pathlib import Path


ROW = re.compile(r'^(?P<key>"(?:\\.|[^"\\])*"|[^\s"]+)\s+(?P<value>"(?:\\.|[^"\\])*")\s*$')
TOKEN = re.compile(r'(\\.|\{[^{}]+\}|\[\[[^\]]+\]\]|https?://\S+|<[^>]+>)')

OVERRIDES = {
    "UI_BUTTON_GAME": "Jogo",
    "UI_BUTTON_DISPLAY": "Tela",
    "UI_BUTTON_SANDBOX": "Modo livre",
    "UI_BUTTON_SAVEGAME": "Jogo salvo",
    "TITLE_SANDBOX": "Modo livre",
    "UI_CHANGE": "Alterar",
    "UI_TEXT_WE_HAVE": "Ajuste a dificuldade de Teardown ao seu estilo de jogo. Você pode reduzir o desafio ou tornar a experiência mais exigente aqui.",
    "LANGUAGE": "Idioma",
    "UI_TOOLTIP_GAME_LANGUAGE": "Idioma dos textos do jogo",
    "UI_TEXT_ADJUST_ALARM": "Ajustar tempo do alarme",
    "UI_TEXT_ADJUST_AMMO": "Ajustar munição",
    "UI_TEXT_ADJUST_HEALTH": "Ajustar vida",
    "UI_TEXT_MISSION_SKIPPING": "Pular missões",
    "UI_TEXT_ALLOW_SPAWN": "Permitir criar objetos",
    "SANDBOX": "Modo livre",
    "SAVEGAME": "Jogo salvo",
    "UI_TEXT_MISSIONS_PLAYED": "Missões jogadas",
    "UI_BUTTON_ENABLED": "Ativado",
    "UI_BUTTON_DISABLED": "Desativado",
    "UI_BUTTON_BACK": "Voltar",
    "UI_BACK": "Voltar",
    "UI_BUTTON_RESET_PROGRESS": "Reiniciar progresso",
    "UI_BUTTON_PLAY_AGAIN": "Jogar novamente",
    "UI_BUTTON_PLAY_MISSION": "Jogar missão",
    "UI_ENGLISH": "English",
    "UI_FRENCH": "Français",
    "UI_ITALIAN": "Italiano",
    "UI_GERMAN": "Deutsch",
    "UI_SCHINESE": "简体中文",
    "UI_JAPANESE": "日本語",
    "UI_RUSSIAN": "Русский",
    "UI_POLISH": "Polski",
    "UI_BUTTON_MESSAGES": "Mensagens",
    "UI_BUTTON_MISSIONS": "Missões",
    "UI_BUTTON_TOOLS": "Ferramentas",
    "LVL_TITLE_VILLA_GORDON_UPPERCASE": "VILA GORDON",
    "LVL_DESC_VILLA_GORDON": "A casa do gerente do shopping e entusiasta das corridas Gordon Woo, de sua filha Freya e de sua noiva Enid Coumans. Uma mansão exclusiva com uma pista de corrida particular no quintal.",
    "TITLE_THE_CAR_WASH": "Lavagem de carros",
    "DESC_THE_CAR_WASH": "Jogue pelo menos três carros caros de Gordon na água",
    "UI_BUTTON_VIEW_EMAIL": "Ver e-mail de: {STRING}",
    "UI_BUTTON_PLAY": "Jogar",
    "UI_BUTTON_EXIT": "Sair",
    "RANK_NAME_TRESPASSER": "Invasor",
    "UI_TEXT_SCORE": "Pontuação",
    "UI_SPANISH": "Português (Brasil)",
    "TOOL_NAME_NONE": "Nenhum",
    "TOOL_NAME_SLEDGE": "Marreta",
    "TOOL_NAME_SPRAY_CAN": "Lata de spray",
    "TOOL_NAME_FIRE_EXTINGUISHER": "Extintor",
    "TOOL_NAME_BLOWTORCH": "Maçarico",
    "TOOL_NAME_FUEL": "Combustível",
    "TOOL_NAME_SHOTGUN": "Espingarda",
    "TOOL_NAME_ROUNDS": "Munição",
    "TOOL_NAME_RANGE": "Alcance",
    "TOOL_NAME_DAMAGE": "Dano",
    "TOOL_NAME_PLANK": "Tábua",
    "TOOL_NAME_PLANKS": "Tábuas",
    "TOOL_NAME_WIDTH": "Largura",
    "TOOL_NAME_MAX_LENGTH": "Comprimento máximo",
    "TOOL_NAME_PIPE_BOMB": "Bomba caseira",
    "TOOL_NAME_BLAST": "Explosão",
    "TOOL_NAME_GUN": "Pistola",
    "TOOL_NAME_BOMB": "Bomba",
    "TOOL_NAME_CABLE": "Cabo",
    "TOOL_NAME_CABLES": "Cabos",
    "TOOL_NAME_STRETCH": "Esticar",
    "TOOL_NAME_ROCKET_LAUNCHER": "Lança-foguetes",
    "TOOL_NAME_ROCKET_BOOSTER": "Propulsor de foguete",
    "TOOL_NAME_POWER": "Potência",
    "TOOL_NAME_TIME": "Tempo",
    "TOOL_NAME_LEAF_BLOWER": "Soprador de folhas",
    "TOOL_NAME_VEHICLE_THRUSTER": "Propulsor de veículo",
    "TOOL_NAME_NITROGLYCERIN": "Nitroglicerina",
    "TOOL_NAME_HUNTING_RIFLE": "Rifle de caça",
}


def load_rows(source: Path) -> list[tuple[str, str]]:
    rows = []
    for number, line in enumerate(source.read_text(encoding="utf-8-sig").splitlines(), 1):
        if not line.strip():
            rows.append(("", ""))
            continue
        match = ROW.fullmatch(line)
        if match is None:
            raise ValueError(f"Formato desconhecido na linha {number}: {source}")
        rows.append((match["key"], match["value"][1:-1]))
    return rows


def tokens(value: str) -> list[str]:
    # Escaped quotes can be added by a translation without changing runtime
    # placeholders; they are part of the string representation, not a variable.
    return [token for token in TOKEN.findall(value) if token != r'\"']


def translate_value(raw: str, translator, segment_cache: dict[str, str]) -> str:
    parts = TOKEN.split(raw)
    output = []
    for part in parts:
        if not part:
            continue
        if TOKEN.fullmatch(part) or not any(character.isalpha() for character in part):
            output.append(part)
            continue
        if part not in segment_cache:
            whitespace = re.fullmatch(r"(\s*)(.*?)(\s*)", part, flags=re.S)
            assert whitespace is not None
            translated_core = translator.translate(whitespace[2])
            segment_cache[part] = (
                whitespace[1] + translated_core.replace("\\", "\\\\").replace('"', '\\"')
                + whitespace[3]
            )
        output.append(segment_cache[part])
    return "".join(output)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("output_dir", type=Path)
    args = parser.parse_args()
    args.output_dir.mkdir(parents=True, exist_ok=True)

    from argostranslate import translate

    languages = translate.get_installed_languages()
    english = next(language for language in languages if language.code == "en")
    brazilian = next(language for language in languages if language.code == "pb")
    translator = english.get_translation(brazilian)
    rows = load_rows(args.source)
    cache_path = args.output_dir / "translation_cache.json"
    cache = json.loads(cache_path.read_text(encoding="utf-8")) if cache_path.exists() else {}
    segment_cache = {}
    output = []
    errors = []
    total = sum(bool(key) for key, _ in rows)
    done = 0
    for key_token, raw in rows:
        if not key_token:
            output.append("")
            continue
        key = key_token.strip('"')
        cache_key = f"{key_token}\u0000{raw}"
        if key in OVERRIDES:
            translated = OVERRIDES[key].replace('"', '\\"')
        elif cache_key in cache:
            translated = cache[cache_key]
        else:
            translated = translate_value(raw, translator, segment_cache)
            cache[cache_key] = translated
        if key.startswith("TOOL_NAME_") and key not in OVERRIDES and not raw.endswith("."):
            translated = translated.rstrip(".")
        if key.endswith("_UPPERCASE") and translated and not translated.isupper():
            translated = translated.upper()
        if sorted(tokens(raw)) != sorted(tokens(translated)):
            errors.append({"key": key, "original_tokens": tokens(raw), "translated_tokens": tokens(translated)})
        output.append(f'{key_token}\t"{translated}"')
        done += 1
        if done % 100 == 0:
            cache_path.write_text(json.dumps(cache, ensure_ascii=False), encoding="utf-8")
            print(f"translated {done}/{total}", flush=True)
    cache_path.write_text(json.dumps(cache, ensure_ascii=False), encoding="utf-8")
    (args.output_dir / "validation.json").write_text(
        json.dumps({"entries": done, "token_mismatches": errors}, ensure_ascii=False, indent=2), encoding="utf-8")
    target = args.output_dir / "strings_spanish.str"
    target.write_text("\n".join(output) + "\n", encoding="utf-8")
    print(f"output {target} mismatches {len(errors)}", flush=True)


if __name__ == "__main__":
    main()
