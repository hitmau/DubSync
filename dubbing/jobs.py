from __future__ import annotations

import json
import logging
import os
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

from ..app.settings import load_settings
from ..providers.omnivoice import OmniVoiceError, OmniVoiceProvider
from ..projects.context import reset_project_context, set_project_context
from .audio import apply_voice_effect, encode_lossless_flac, wav_duration_ms


class DubbingWorker:
    """Persistent SQLite queue with one local worker and bounded retries."""

    def __init__(self, service):
        self.service = service
        self.thread = None
        self.stop_event = threading.Event()
        self.provider_stop_marker = service.data_root / ".omnivoice-stopped"
        self.paused = self.provider_stop_marker.exists()
        self.pause_lock = threading.Lock()
        self.active_job = threading.Event()
        self.worker_id = f"dub-worker-{os.getpid()}"
        self.log_lock = threading.Lock()
        self.auto_publish_callback = None
        self.scope_path = service.data_root / ".dubbing-project.json"
        try:
            self.project_scope = json.loads(self.scope_path.read_text(encoding="utf-8"))["project_id"]
        except (OSError, ValueError, KeyError, TypeError):
            self.project_scope = None

    def set_project_scope(self, project_id: str):
        """Resume the selected project's queue without consuming another game's jobs."""
        with self.pause_lock:
            if self.active_job.is_set() and self.project_scope != project_id:
                raise RuntimeError("Aguarde a fala atual terminar antes de mudar a fila de projeto.")
            self.scope_path.parent.mkdir(parents=True, exist_ok=True)
            temporary = self.scope_path.with_suffix(".tmp")
            temporary.write_text(json.dumps({"project_id": project_id}), encoding="utf-8")
            os.replace(temporary, self.scope_path)
            self.project_scope = project_id

    def start(self):
        if self.thread and self.thread.is_alive():
            return
        self.service.interrupt_jobs(requeue=self.provider_stop_marker.exists())
        self.stop_event.clear()
        self.thread = threading.Thread(target=self._run, name="dubsync-tts-worker", daemon=True)
        self.thread.start()

    def stop(self):
        self.stop_event.set()

    def pause(self):
        with self.pause_lock:
            self.paused = True

    def resume(self):
        with self.pause_lock:
            self.paused = False

    def is_paused(self):
        with self.pause_lock:
            return self.paused

    def pause_provider(self):
        with self.pause_lock:
            self.provider_stop_marker.parent.mkdir(parents=True, exist_ok=True)
            self.provider_stop_marker.write_text("stopped\n", encoding="utf-8")
            self.paused = True

    def resume_provider(self):
        with self.pause_lock:
            self.provider_stop_marker.unlink(missing_ok=True)
            self.paused = False

    def _log(self, **record):
        log_path = self.service.project_data_root / "logs" / "jobs.jsonl"
        log_path.parent.mkdir(parents=True, exist_ok=True)
        entry = {"at": datetime.now(timezone.utc).isoformat(), **record}
        with self.log_lock, log_path.open("a", encoding="utf-8") as stream:
            stream.write(json.dumps(entry, ensure_ascii=False) + "\n")

    def _run(self):
        while not self.stop_event.is_set():
            if self.is_paused():
                self.stop_event.wait(0.25)
                continue
            if not self.service.has_queued_jobs(self.project_scope):
                self.stop_event.wait(0.7)
                continue
            settings = load_settings()["dubbing"]
            provider = OmniVoiceProvider(settings["base_url"], settings["timeout_seconds"])
            try:
                if not provider.model_status().get("model_loaded"):
                    self.stop_event.wait(2)
                    continue
            except OmniVoiceError:
                self.stop_event.wait(2)
                continue
            with self.pause_lock:
                if self.paused or self.stop_event.is_set():
                    continue
                context = self.service.next_queued_job(self.worker_id, self.project_scope)
                if context:
                    self.active_job.set()
            if not context:
                self.stop_event.wait(0.7)
                continue
            token = set_project_context(context.get("project_id") or "replaced")
            try:
                self._process(context)
            finally:
                reset_project_context(token)
                self.active_job.clear()

    def _process(self, context: dict):
        job, take, line, profile, reference = (
            context["job"], context["take"], context["line"], context["profile"], context["reference"],
        )
        settings = load_settings()["dubbing"]
        provider = OmniVoiceProvider(settings["base_url"], settings["timeout_seconds"])
        try:
            status = provider.model_status()
            if not status.get("model_loaded"):
                raise OmniVoiceError("O modelo OmniVoice ainda está carregando.", 503, "model_loading")
            if not profile or not line:
                raise RuntimeError("Dados do job incompletos.")
            container_reference_path = None
            if profile["voice_mode"] == "clone" or profile.get("provider_voice_key") == "dubsync:design-candidate":
                if not reference or not context.get("reference_path"):
                    raise RuntimeError("Referência vocal não encontrada.")
                ref_path = Path(context["reference_path"]).resolve()
                container_reference_path = ref_path.relative_to(self.service.data_root.resolve()).as_posix()
                provider.prepare_voice(profile["voice_profile_id"], container_reference_path,
                                       reference.get("reference_text"), profile["language"])
            project_relative = self.service.project_data_root.resolve().relative_to(
                self.service.data_root.resolve()).as_posix()
            output_relative = f"{project_relative}/temp/omnivoice/{take['take_id']}.wav"
            take_generation_settings = dict(take.get("generation_settings_json") or {})
            voice_effect = take_generation_settings.pop("voice_effect", "none")
            is_standalone_sigh = str(take.get("text_used") or "").strip().casefold() == "[sigh]"
            provider_text = take["text_used"]
            if not is_standalone_sigh:
                # Keep ordinary production speech deterministic. Standalone
                # non-verbal tags carry their own sampling settings from the
                # take; overwriting them with zero can make OmniVoice return
                # an empty WAV for [sigh].
                take_generation_settings["position_temperature"] = 0.0
                take_generation_settings["class_temperature"] = 0.0
            else:
                # OmniVoice accepts [sigh] as a token but returns no samples
                # when it is the entire text. Keep the editorial text untouched
                # and provide a short vowel anchor so the model synthesizes the
                # intended breathy, wordless exhale instead of an empty WAV.
                provider_text = "[sigh] Ah..."
            response = provider.generate({
                "take_id": take["take_id"], "voice_profile_id": profile["voice_profile_id"],
                "voice_mode": "clone", "text": provider_text,
                "language": (line["dub_language"] or "pt").split("-")[0].lower(),
                "speed": take["speed_used"], "instruct": "",
                "generation_settings": take_generation_settings,
                "output_relative_path": output_relative,
            })
            provider_job_id = response["job_id"]
            self.service.set_provider_job(job["job_id"], provider_job_id)
            deadline = time.monotonic() + max(60, int(settings["timeout_seconds"]))
            provider_job = None
            while time.monotonic() < deadline and not self.stop_event.wait(2):
                provider_job = provider.job(provider_job_id)
                if provider_job.get("status") in {"completed", "error"}:
                    break
            else:
                raise OmniVoiceError("Tempo limite da geração OmniVoice excedido.", None, "provider_timeout")
            if provider_job.get("status") != "completed":
                provider_error = str(provider_job.get("error") or "").strip()
                raise OmniVoiceError(
                    provider_error or "A geração OmniVoice falhou; confira a referência e tente novamente.",
                    None, "generation_failed",
                )
            audio_bytes = provider.audio(take["take_id"])
            if len(audio_bytes) <= 44:
                raise OmniVoiceError(
                    "OmniVoice concluiu a geração, mas retornou um WAV sem amostras de áudio. "
                    "A tentativa será repetida; se persistir, gere novamente a fala.",
                    None, "empty_audio",
                )
            audio_bytes = apply_voice_effect(audio_bytes, voice_effect)
            master_format = str(settings.get("master_format") or "flac_24khz_mono").strip().lower()
            use_flac = master_format == "flac_24khz_mono"
            final_path = self.service.project_audio_path(
                take["occurrence_id"], take["take_id"], ".flac" if use_flac else ".wav",
            )
            final_path.parent.mkdir(parents=True, exist_ok=True)
            source_temporary = final_path.with_name(f"{take['take_id']}.wav.tmp")
            encoded_temporary = final_path.with_name(f"{take['take_id']}.flac.tmp")
            try:
                with source_temporary.open("wb") as stream:
                    stream.write(audio_bytes)
                    stream.flush()
                    os.fsync(stream.fileno())
                if use_flac:
                    duration = encode_lossless_flac(source_temporary, encoded_temporary)
                    if encoded_temporary.stat().st_size < source_temporary.stat().st_size:
                        os.replace(encoded_temporary, final_path)
                        source_temporary.unlink(missing_ok=True)
                    else:
                        final_path = self.service.project_audio_path(
                            take["occurrence_id"], take["take_id"], ".wav",
                        )
                        os.replace(source_temporary, final_path)
                else:
                    duration = wav_duration_ms(source_temporary)
                    if duration <= 0:
                        raise RuntimeError("O take retornado está vazio.")
                    final_path = self.service.project_audio_path(
                        take["occurrence_id"], take["take_id"], ".wav",
                    )
                    os.replace(source_temporary, final_path)
            finally:
                source_temporary.unlink(missing_ok=True)
                encoded_temporary.unlink(missing_ok=True)
            if duration <= 0:
                raise RuntimeError("O take retornado está vazio.")
            temp_output = self.service.project_data_root / "temp" / "omnivoice" / f"{take['take_id']}.wav"
            try:
                temp_output.unlink(missing_ok=True)
            except OSError:
                pass
            result = self.service.complete_job(job["job_id"], final_path, duration)
            if result.get("status") == "generated":
                publication = None
                try:
                    if self.auto_publish_callback is not None:
                        publication = self.auto_publish_callback(context.get("project_id"))
                except Exception as error:
                    logging.getLogger(__name__).exception("Falha ao enfileirar a sincronização automática do take %s.", take["take_id"])
                    publication = {"status": "failed", "message": f"{type(error).__name__}: {error}"[:240]}
                if not publication or publication.get("status") not in {"queued", "deferred"}:
                    message = str((publication or {}).get("message") or
                                  "Sincronização automática com o jogo não configurada.")[:1000]
                    # Without a game integration the take simply waits for human approval.
                    status_after = "generated" if (publication or {}).get("status") == "not_ready" else "publish_error"
                    self.service.set_take_publication_status([take["take_id"]], status_after,
                                                             None if status_after == "generated" else message)
                    self._log(job_id=job["job_id"], take_id=take["take_id"], status="publish_error",
                              error_type="runtime_publish_not_queued")
            self._log(job_id=job["job_id"], take_id=take["take_id"], status="completed",
                      duration_ms=duration, provider=status.get("provider_version"), model=status.get("model_name"))
            logging.getLogger(__name__).info("Take %s gerado; sincronização com o jogo solicitada (%s ms).",
                                             take["take_id"], duration)
        except Exception as error:
            if self.is_paused():
                self.service.requeue_interrupted_job(job["job_id"])
                self._log(job_id=job["job_id"], take_id=take["take_id"], status="queued",
                          error_type="interrupted_by_user")
                return
            message = str(error)[:600] if isinstance(error, OmniVoiceError) else "Falha na geração; consulte o estado do serviço e tente novamente."
            result = self.service.fail_job(job["job_id"], message, retry=True)
            self._log(job_id=job["job_id"], take_id=take["take_id"], status=result["status"],
                      attempt=result.get("attempt"), max_attempts=result.get("max_attempts"),
                      error_type=type(error).__name__)
            if result["status"] == "queued":
                self.stop_event.wait(min(2 * int(result["attempt"]), 6))
