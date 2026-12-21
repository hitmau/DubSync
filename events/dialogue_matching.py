"""Read-only fuzzy matching from recent OCR text to the project's dialogue catalog."""

from __future__ import annotations

from collections.abc import Iterable, Mapping

from rapidfuzz.fuzz import ratio, token_sort_ratio

from .normalize import normalize_text

MIN_SUGGESTION_SCORE = 55.0


def _text_score(ocr_text: str, candidate_text: str) -> float:
    """Blend character and word-order-insensitive scores for OCR typo tolerance."""
    left = normalize_text(ocr_text)
    right = normalize_text(candidate_text)
    if not left or not right:
        return 0.0
    if left == right:
        return 100.0
    # Ratio catches character substitutions; token sorting helps when OCR reads
    # centered words in a slightly different order. Keeping the latter weighted
    # lightly avoids high scores for phrases that merely share the same words.
    return float(ratio(left, right) * 0.85 + token_sort_ratio(left, right) * 0.15)


def best_dialogue_match(ocr_text: str, candidates: Iterable[Mapping],
                        character_hint: str | None = None) -> dict | None:
    """Return the best informational catalog suggestion without changing OCR data.

    Candidates should already be scoped to one project and carry only lines that
    have at least one occurrence. The score is textual; speaker agreement is
    reported separately and only breaks near-ties.
    """
    if not normalize_text(ocr_text):
        return None

    normalized_character = normalize_text(character_hint or "")
    ranked: list[tuple[float, bool, dict]] = []
    for raw in candidates:
        source_text = str(raw.get("source_text") or "").strip()
        dub_text = str(raw.get("dub_text") or "").strip()
        source_score = _text_score(ocr_text, source_text)
        dub_score = _text_score(ocr_text, dub_text)
        if source_score >= dub_score:
            score, matched_on = source_score, "source_text"
        else:
            score, matched_on = dub_score, "dub_text"
        if score <= 0:
            continue

        character = str(raw.get("character") or "").strip()
        aliases = [str(value).strip() for value in (raw.get("character_aliases") or [])
                   if str(value).strip()]
        character_match = bool(normalized_character and any(
            normalize_text(name) == normalized_character for name in [character, *aliases]
        ))
        result = {
            "line_id": str(raw.get("line_id") or ""),
            "source_text": source_text,
            "dub_text": dub_text,
            "character": character,
            "score": round(score, 1),
            "matched_on": matched_on,
            "character_match": character_match,
            "occurrence_count": int(raw.get("occurrence_count") or 0),
            "occurrence_ids": list(raw.get("occurrence_ids") or [])[:5],
        }
        ranked.append((score, character_match, result))

    if not ranked:
        return None
    # Speaker metadata may resolve an otherwise indistinguishable text match,
    # but does not inflate the user-visible text similarity score.
    ranked.sort(key=lambda item: (-item[0], -int(item[1]), item[2]["line_id"]))
    best_score = ranked[0][0]
    if best_score < MIN_SUGGESTION_SCORE:
        return None

    # Textually identical lines can belong to different route branches. Keep
    # those choices visible instead of presenting an arbitrary line_id winner.
    tied = [item for item in ranked if best_score - item[0] <= 1.0]
    matching_speakers = [item for item in tied if item[1]] if normalized_character else []
    if len(matching_speakers) == 1:
        best = matching_speakers[0][2]
        alternatives = []
    else:
        best = ranked[0][2]
        alternatives = [item[2] for item in tied if item[2]["line_id"] != best["line_id"]]

    best["ambiguous"] = bool(alternatives)
    best["alternatives"] = alternatives[:3]
    if best["score"] < MIN_SUGGESTION_SCORE:
        return None
    if best["ambiguous"]:
        best["strength"] = "ambiguous"
        return best
    best["strength"] = ("strong" if best["score"] >= 90 else
                         "possible" if best["score"] >= 70 else "weak")
    return best
