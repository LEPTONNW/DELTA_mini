"""Start the bundled Strata Control with a tokenizer from the selected model."""

import json
import os
from pathlib import Path
import subprocess
import sys
import threading


def enforce_prefill_chunk(server, policy):
    minimum = policy["minimum"]
    maximum = policy["maximum"]

    class PrefillEngine(server.StrataEngine):
        def __init__(self, exe, args, *options, **kwargs):
            # Strata may reenter its constructor to recover from a drafter or driver startup failure.
            if getattr(self, "_checking_prefill", False):
                super().__init__(exe, args, *options, **kwargs)
                return
            self._checking_prefill = True
            self._prefill_rejected = False
            try:
                try:
                    super().__init__(exe, args, *options, **kwargs)
                    return
                except server.EngineDied:
                    if not self._prefill_rejected and not server.vram_fit.engine_stop_reason(
                        server.start_log_text(self.log_path, self.log_start).splitlines()
                    ):
                        raise
                    exe, actual_args, *restart_options = self.spawn
                    retry_args = list(actual_args)
                    for flag, value in (("--chunk", minimum), ("--vram-reserve-mib", policy["retry_reserve_mib"])):
                        if flag in retry_args:
                            retry_args[retry_args.index(flag) + 1] = str(value)
                        else:
                            retry_args.extend((flag, str(value)))
                    if retry_args == actual_args:
                        raise
                print(f"[DELTA MINI] 프리필 블록 {minimum:,}토큰으로 다시 시작합니다.", flush=True)
                super().__init__(exe, retry_args, *restart_options)
            finally:
                self._checking_prefill = False

        def _ready_pump(self, proc, out):
            # Check the native INFO value before handing READY to Control, including on automatic reloads.
            chunk = 0
            ready = False
            try:
                for line in proc.stdout:
                    if line.startswith("INFO "):
                        for field in line.split():
                            if field.startswith("chunk=") and field[6:].isdigit():
                                chunk = int(field[6:])
                    if line.startswith("READY"):
                        if not minimum <= chunk <= maximum:
                            self._prefill_rejected = True
                            print(f"[DELTA MINI] 프리필 블록 {chunk:,}토큰 거부 · 필요한 범위 {minimum:,}~{maximum:,}토큰", flush=True)
                            proc.terminate()
                            return
                        print(f"[DELTA MINI] 프리필 블록 확정 · {chunk:,}토큰", flush=True)
                        ready = True
                        out.put(line)
                        return
                    out.put(line)
            except (OSError, ValueError):
                pass
            finally:
                if not ready:
                    out.put(None)

    server.StrataEngine = PrefillEngine


def report_explicit_dspark(server):
    describe_draft = server.inkling_kind.drafting_info

    def drafting_info(args, info=None, log_text=None):
        result = describe_draft(args, info, log_text)
        if any(option == "--draft" and value == "dspark" for option, value in zip(args, args[1:])):
            # This engine reports both draft algorithms as dspark. Control otherwise labels both DFlash2.
            native = (info or {}).get("drafting")
            if native == "dspark":
                result["drafting"] = "dspark"
            elif native == "off":
                result["drafting_note"] = "The engine started without D-Spark. See its log for details."
        return result

    server.inkling_kind.drafting_info = drafting_info


def serve_with_openai_alias(server, arguments, settings):
    primary_serve = server.serve
    alias = None

    def serve(svc, host, port):
        nonlocal alias
        primary = primary_serve(svc, host=host, port=port)
        # Both addresses share Strata's HTTP handler, generation queue and context cache.
        alias_port = settings["port"]
        try:
            alias = server.Server(("127.0.0.1", alias_port), primary.RequestHandlerClass)
        except OSError as exc:
            print(f"[DELTA MINI] OpenAI API 포트 {alias_port} 열기 실패 · {exc}", flush=True)
        else:
            threading.Thread(target=alias.serve_forever, daemon=True).start()
            Path(settings["ready"]).touch()
        return primary

    server.serve = serve
    try:
        return server.main(arguments)
    finally:
        server.serve = primary_serve
        if alias is not None:
            alias.shutdown()
            alias.server_close()


def main():
    sys.path.insert(0, str(Path.cwd()))
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from StrataProgress import install_progress_logs
    from serve import server
    from serve.frontend import InklingOutputParser
    from tools.inkling_tokenizer import convert_files

    profile = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8-sig"))
    tokenizer = Path(profile["tokenizer"])
    if not (tokenizer / "vocab.json").is_file():
        model = Path(profile["args"][1])
        raw = tokenizer.with_name("tokenizer-export")
        raw.mkdir(parents=True, exist_ok=True)
        env = dict(os.environ)
        env["PATH"] = os.pathsep.join([*profile["lib_dirs"], env.get("PATH", "")])
        subprocess.run(
            [profile["exe"], "--export-tokenizer", str(model), str(raw)],
            cwd=profile["cwd"], env=env, check=True, timeout=60,
        )
        convert_files(raw / "tokenizer.hf.json", raw / "chat_template.jinja", tokenizer)
    enforce_prefill_chunk(server, profile["prefill"])
    if profile.get("env", {}).get("STRATA_INK_DRAFTER") == "dspark":
        report_explicit_dspark(server)
    install_progress_logs(server, InklingOutputParser)
    return serve_with_openai_alias(server, sys.argv[2:], profile["openai_alias"])


if __name__ == "__main__":
    raise SystemExit(main())
