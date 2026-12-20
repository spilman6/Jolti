"""Local voice generation service for Jolti's Voice Studio.

Jolti starts this script on demand with the Chatterbox virtual environment and stops
it on exit. It listens on 127.0.0.1 only, requires a per-launch token, and runs
Hugging Face libraries offline, so text and audio never leave this computer.

Chatterbox itself is not modified: progress and cancellation hook its loops at runtime.
"""
import argparse
import collections
import ctypes
import gc
import hashlib
import logging
import os
import queue
import random
import secrets
import socket
import threading
import uuid
from pathlib import Path
from typing import Literal, Optional

# Set before any model library is imported.
os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"

import uvicorn
from fastapi import Depends, FastAPI, Header, HTTPException
from pydantic import BaseModel, Field

log = logging.getLogger("jolti-voice")

IDLE_UNLOAD_SECONDS = 600
MAX_WAITING_JOBS = 20
FINISHED_JOBS_KEPT = 50
TOKENS_PER_CHARACTER = 25 / 17  # 25 speech tokens per second, about 17 characters per second
TURBO_REPO = "ResembleAI/chatterbox-turbo"
# Share of the time spent on speech tokens (the rest is the audio decoder), from local benchmarks.
TOKEN_SHARE = {"turbo": 0.78, "standard": 0.54}
DECODER_STEPS = {"turbo": 2, "standard": 10}


class Canceled(Exception):
    pass


class UserError(Exception):
    """An error whose message is suitable to show in Jolti."""


class Segment(BaseModel):
    text: str = Field(min_length=1, max_length=600)
    pause_after: float = Field(default=0, ge=0, le=5)


class JobRequest(BaseModel):
    id: uuid.UUID
    profile_id: uuid.UUID
    engine: Literal["turbo", "standard"]
    segments: list[Segment] = Field(min_length=1, max_length=500)
    temperature: float = Field(default=0.8, ge=0.1, le=1.5)
    # Standard only. Chatterbox cannot run with cfg_weight 0.
    exaggeration: float = Field(default=0.5, ge=0.25, le=1.5)
    cfg_weight: float = Field(default=0.5, ge=0.1, le=1.0)
    seed: Optional[int] = Field(default=None, ge=1, le=2**31 - 1)


class Job:
    def __init__(self, request: JobRequest):
        self.request = request
        self.state = "queued"  # queued, loading, preparing, generating, done, failed, canceled
        self.segment = 0
        self.fraction = 0.0
        self.error = None
        self.audio_seconds = 0.0
        self.cancel = threading.Event()

    @property
    def finished(self):
        return self.state in ("done", "failed", "canceled")


class Studio:
    """Owns the job queue and at most one loaded model, both used by a single worker thread."""

    def __init__(self, data_dir: Path):
        self.profiles = data_dir / "profiles"
        self.generations = data_dir / "generations"
        self.generations.mkdir(parents=True, exist_ok=True)
        for leftover in self.generations.glob("*.part"):
            leftover.unlink(missing_ok=True)
        self.jobs = collections.OrderedDict()
        self.lock = threading.Lock()
        self.pending = queue.Queue()
        self.current = None
        self.engine = None
        self.model = None
        self.reference_hash = None
        self.reference_conds = None
        threading.Thread(target=self._work, name="voice-worker", daemon=True).start()

    def submit(self, request: JobRequest):
        with self.lock:
            if str(request.id) in self.jobs:
                raise HTTPException(409, "This generation already exists.")
            if sum(not job.finished for job in self.jobs.values()) >= MAX_WAITING_JOBS:
                raise HTTPException(429, "Too many generations are waiting. Let some finish first.")
            job = Job(request)
            self.jobs[str(request.id)] = job
            finished = [key for key, value in self.jobs.items() if value.finished]
            for key in finished[:-FINISHED_JOBS_KEPT]:
                del self.jobs[key]
            self.pending.put(job)
            return job

    def cancel(self, job: Job):
        with self.lock:
            job.cancel.set()
            if job.state == "queued":
                job.state = "canceled"

    def describe(self, job: Job):
        with self.lock:
            active = [other for other in self.jobs.values() if not other.finished]
            ahead = active.index(job) if job in active else 0
        return {
            "state": job.state,
            "segment": job.segment,
            "segment_count": len(job.request.segments),
            "fraction": round(job.fraction, 4),
            "jobs_ahead": ahead,
            "audio_seconds": job.audio_seconds,
            "error": job.error,
        }

    def _work(self):
        while True:
            try:
                job = self.pending.get(timeout=IDLE_UNLOAD_SECONDS)
            except queue.Empty:
                self._unload()
                continue
            with self.lock:
                if job.finished:  # canceled while waiting
                    continue
                job.state = "loading"
            self.current = job
            try:
                self._run(job)
                job.state = "done"
            except Canceled:
                job.state = "canceled"
            except UserError as error:
                job.error, job.state = str(error), "failed"
            except MemoryError:
                self._unload()
                job.error, job.state = "Not enough memory. Close other apps and try again.", "failed"
            except Exception as error:
                log.exception("Generation failed")
                job.error, job.state = f"Generation failed: {error}", "failed"
            finally:
                self.current = None

    def _unload(self):
        self.model = self.engine = self.reference_hash = self.reference_conds = None
        gc.collect()

    def _check_canceled(self):
        if self.current is not None and self.current.cancel.is_set():
            raise Canceled()

    def _load(self, engine: str):
        if self.engine == engine:
            return
        self._unload()  # Release the other engine before loading this one.
        try:
            import chatterbox.models.s3gen.flow_matching as flow_matching
            import chatterbox.models.t3.t3 as t3
        except ImportError as error:
            raise UserError(f"Chatterbox could not be loaded from its Python environment: {error}")
        t3.tqdm = self._token_loop
        flow_matching.tqdm = lambda iterable, *args, **kwargs: iterable
        self._check_canceled()

        from huggingface_hub.errors import LocalEntryNotFoundError
        try:
            if engine == "turbo":
                from huggingface_hub import snapshot_download
                from chatterbox.tts_turbo import ChatterboxTurboTTS
                # Turbo uses s3gen_meanflow; the repository's larger s3gen file is never loaded.
                path = snapshot_download(TURBO_REPO, local_files_only=True, ignore_patterns=["s3gen.safetensors"],
                                         allow_patterns=["*.safetensors", "*.json", "*.txt", "*.pt", "*.model"])
                model = ChatterboxTurboTTS.from_local(path, "cpu")
            else:
                from chatterbox.tts import ChatterboxTTS
                model = ChatterboxTTS.from_pretrained("cpu")
        except (LocalEntryNotFoundError, FileNotFoundError) as error:
            log.error("Model files missing: %s", error)
            raise UserError(f"The {engine.capitalize()} model files are not on this computer. "
                            "See Voice Studio in Jolti's README for setup.")

        estimator = model.s3gen.flow.decoder.estimator
        original = estimator.forward

        def forward(*args, **kwargs):
            self._check_canceled()
            result = original(*args, **kwargs)
            self._decoder_step()
            return result

        estimator.forward = forward
        self.model, self.engine = model, engine

    def _token_loop(self, iterable, *args, **kwargs):
        """Stands in for tqdm around Chatterbox's token loop."""
        job = self.current
        text = job.request.segments[job.segment - 1].text
        expected = max(20, len(text) * TOKENS_PER_CHARACTER)
        self._decoder_steps_done = 0
        for index, item in enumerate(iterable):
            self._check_canceled()
            self._report(TOKEN_SHARE[job.request.engine] * min(index / expected, 1))
            yield item

    def _decoder_step(self):
        if self.current is None:
            return
        engine = self.current.request.engine
        self._decoder_steps_done += 1
        share = TOKEN_SHARE[engine]
        self._report(share + (0.97 - share) * min(self._decoder_steps_done / DECODER_STEPS[engine], 1))

    def _report(self, segment_fraction: float):
        job = self.current
        lengths = [len(segment.text) for segment in job.request.segments]
        done = sum(lengths[:job.segment - 1]) + lengths[job.segment - 1] * segment_fraction
        job.fraction = max(job.fraction, done / sum(lengths))

    def _use_reference(self, job: Job):
        """Process the recording only when its contents differ from the last one used."""
        path = self.profiles / f"{job.request.profile_id}.wav"
        if not path.is_file():
            raise UserError("The voice profile's recording is missing. Choose or create another profile.")
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        if digest != self.reference_hash:
            self.model.prepare_conditionals(str(path), exaggeration=job.request.exaggeration)
            self.reference_conds, self.reference_hash = self.model.conds, digest
        self.model.conds = self.reference_conds

    def _run(self, job: Job):
        self._load(job.request.engine)
        self._check_canceled()
        job.state = "preparing"
        self._use_reference(job)
        self._check_canceled()

        import numpy as np
        import soundfile
        import torch

        request = job.request
        settings = {"temperature": request.temperature}
        if request.engine == "standard":
            settings.update(exaggeration=request.exaggeration, cfg_weight=request.cfg_weight)
        seed = request.seed or secrets.randbelow(2**31 - 1000) + 1
        rate = self.model.sr
        pieces = []
        job.state = "generating"
        for index, segment in enumerate(request.segments):
            job.segment = index + 1
            torch.manual_seed(seed + index)
            random.seed(seed + index)
            np.random.seed((seed + index) % 2**32)
            wav = self.model.generate(segment.text, **settings)
            self._check_canceled()
            pieces.append(wav.squeeze(0).numpy())
            if segment.pause_after and index < len(request.segments) - 1:
                pieces.append(np.zeros(int(segment.pause_after * rate), dtype=np.float32))
            self._report(1)

        audio = np.concatenate(pieces)
        target = self.generations / f"{request.id}.wav"
        partial = target.with_suffix(".part")
        try:
            soundfile.write(str(partial), audio, rate, format="WAV", subtype="PCM_16")
            os.replace(partial, target)
        finally:
            partial.unlink(missing_ok=True)
        job.audio_seconds = len(audio) / rate
        job.fraction = 1.0


def create_app(studio: Studio, token: str) -> FastAPI:
    def authorize(x_jolti_token: str = Header(default="")):
        if not secrets.compare_digest(x_jolti_token.encode(), token.encode()):
            raise HTTPException(401, "Unauthorized")

    app = FastAPI(docs_url=None, redoc_url=None, openapi_url=None, dependencies=[Depends(authorize)])

    def find(job_id: uuid.UUID) -> Job:
        job = studio.jobs.get(str(job_id))
        if job is None:
            raise HTTPException(404, "Unknown generation")
        return job

    @app.get("/health")
    def health():
        return {"status": "ok", "loaded_engine": studio.engine}

    @app.post("/jobs")
    def submit(request: JobRequest):
        return studio.describe(studio.submit(request))

    @app.get("/jobs/{job_id}")
    def status(job_id: uuid.UUID):
        return studio.describe(find(job_id))

    @app.post("/jobs/{job_id}/cancel")
    def cancel(job_id: uuid.UUID):
        job = find(job_id)
        studio.cancel(job)
        return studio.describe(job)

    return app


def exit_with_parent(pid: int):
    """End this process as soon as Jolti ends, even if Jolti crashed or was killed."""
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.OpenProcess.restype = ctypes.c_void_p
    kernel32.WaitForSingleObject.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
    handle = kernel32.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if handle:
        kernel32.WaitForSingleObject(handle, 0xFFFFFFFF)
    os._exit(0)


def lower_priority():
    """Keep dictation and the rest of the desktop responsive during generation."""
    kernel32 = ctypes.WinDLL("kernel32")
    kernel32.GetCurrentProcess.restype = ctypes.c_void_p
    kernel32.SetPriorityClass.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
    kernel32.SetPriorityClass(kernel32.GetCurrentProcess(), 0x00004000)  # BELOW_NORMAL


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--data-dir", type=Path, required=True)
    parser.add_argument("--parent-pid", type=int, required=True)
    args = parser.parse_args()
    token = os.environ.pop("JOLTI_VOICE_TOKEN", "")
    if not token:
        parser.error("JOLTI_VOICE_TOKEN is required")

    logging.basicConfig(level=logging.WARNING)
    threading.Thread(target=exit_with_parent, args=(args.parent_pid,), daemon=True).start()
    lower_priority()

    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.bind(("127.0.0.1", 0))
    app = create_app(Studio(args.data_dir), token)
    print(f"JOLTI_VOICE_PORT={listener.getsockname()[1]}", flush=True)
    uvicorn.Server(uvicorn.Config(app, log_level="warning", access_log=False)).run(sockets=[listener])


if __name__ == "__main__":
    main()
