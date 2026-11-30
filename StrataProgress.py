"""Request-scoped progress logs for the bundled Inkling engine."""

from contextvars import ContextVar
from dataclasses import dataclass
import time


DIALECT_PHASES = {
    "think": "Thinking",
    "think_end": "Thinking",
    "tool_json": "Tool Call",
    "tool_text": "Tool Call",
    "text": "Answer",
    "text_end": "Answer",
}


@dataclass
class RequestProgress:
    cancel: object
    phase: str = "Decoding"
    logged_phase: str | None = None
    phase_first_token: int = 0
    phase_started: float = 0.0
    last_prefill_log: float | None = None

    def log(self, message):
        request_id = getattr(self.cancel, "_strata_request_id", "")
        request = f" [요청 {request_id[:8]}]" if request_id else ""
        print(f"[strata]{request} {message}", flush=True)

    def report_prefill(self, sample, rate):
        now = time.monotonic()
        if self.last_prefill_log is not None and now - self.last_prefill_log < 1.0 and sample[0] < sample[1]:
            return
        self.last_prefill_log = now
        read, total = sample
        speed = f" · {rate:,.1f} tok/s" if rate and rate > 0 else ""
        self.log(f"프리필 진행 · {read:,}/{total:,}토큰{speed}")


def install_progress_logs(server, parser_type):
    active = ContextVar("delta_mini_progress", default=None)

    def observe_prefill(engine, events, current):
        previous = engine.progress
        for event in events:
            sample = engine.progress
            if sample is not None and sample is not previous:
                current.report_prefill(sample, engine.prefill_tok_s_mean)
            previous = sample
            yield event

    class LoggedEngine(server.StrataEngine):
        def _control(self, cancel, *args, **kwargs):
            events = super()._control(cancel, *args, **kwargs)
            current = active.get()
            # Batch progress is shared on the engine. Only read it while this request owns its control stream.
            if current is not None and current.cancel is cancel:
                events = observe_prefill(self, events, current)
            yield from events

        def generate(self, ids, max_new, sampling, cancel, *args, **kwargs):
            events = super().generate(ids, max_new, sampling, cancel, *args, **kwargs)
            current = active.get()
            if not self.batch and current is not None and current.cancel is cancel:
                events = observe_prefill(self, events, current)
            yield from events

    class LoggedParser(parser_type):
        def _dispatch(self, chunks):
            events = super()._dispatch(chunks)
            current = active.get()
            if current is not None:
                phase = DIALECT_PHASES.get(self._dialect.state)
                if any(event.kind.startswith("tool_") for event in events):
                    phase = "Tool Call"
                elif phase is None and any(event.kind == "content" for event in events):
                    phase = "Answer"
                elif phase is None and any(event.kind == "reasoning" for event in events):
                    phase = "Thinking"
                current.phase = phase or "Decoding"
            return events

    class LoggedService(server.Service):
        def __init__(self, *args, **kwargs):
            super().__init__(*args, **kwargs)
            if self.parser_cls is parser_type:
                self.parser_cls = LoggedParser

        def run(self, ids, thinking, tools, max_new, sampling, cancel, *args, **kwargs):
            events = super().run(ids, thinking, tools, max_new, sampling, cancel, *args, **kwargs)
            if self.parser_cls is not LoggedParser:
                yield from events
                return
            marker = active.set(RequestProgress(cancel))
            try:
                yield from events
            finally:
                active.reset(marker)

        def _progress(self, last_print, every=1.0, st=None):
            current = active.get()
            if current is None:
                return super()._progress(last_print, every=every, st=st)
            status = self.status if st is None else st
            now = time.time()
            if status.get("first_token") is None:
                if current.last_prefill_log is None and now - last_print >= every:
                    current.log(f"프리필 대기 · 입력 {status['prompt_tokens']:,}토큰 · {now - status['started']:.0f}초 경과")
                    return now
                return last_print

            generated = status["generated"]
            if current.logged_phase is None and current.phase != "Decoding":
                current.log("Decoding · 생성 시작")
            if current.phase != current.logged_phase:
                current.logged_phase = current.phase
                current.phase_first_token = generated
                current.phase_started = now
            elif now - last_print < every:
                return last_print

            count = generated - current.phase_first_token + 1
            elapsed = now - current.phase_started
            speed = f" · {(count - 1) / elapsed:,.1f} tok/s" if elapsed >= 0.25 and count > 1 else ""
            current.log(f"{current.phase} · {count:,}토큰 · 전체 {generated:,}토큰{speed}")
            return now

    server.StrataEngine = LoggedEngine
    server.Service = LoggedService
