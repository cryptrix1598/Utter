"""Stands in for AIOS2: first word after 350 ms, then ~12 ms a word piece, about 1 s in all."""
import json, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
WORDS = "Fair question. You only pay for the plan we agreed on, and if we fall short of the meetings in it, we keep working until you have them. How many jobs a month would make this worth it for you?".split()
class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *a): pass
    def do_POST(self):
        b = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if "warm" in b:
            self.send_response(200); self.send_header("Content-Length", "11"); self.end_headers(); self.wfile.write(b'{"ok":true}'); return
        print("CALL", " | ".join(l["who"] + ": " + l["text"] for l in b["transcript"]), flush=True)
        self.send_response(200)
        self.send_header("Content-Type", "application/x-ndjson"); self.send_header("X-Content-Type-Options", "nosniff"); self.send_header("Transfer-Encoding", "chunked"); self.end_headers()
        def send(o):
            d = (json.dumps(o) + "\n").encode(); self.wfile.write(b"%x\r\n%s\r\n" % (len(d), d)); self.wfile.flush()
        try:
            time.sleep(0.35)
            for i in range(1, len(WORDS) + 1): send({"say": " ".join(WORDS[:i])}); time.sleep(0.017)
            send({"say": " ".join(WORDS), "tip": "Ask about job count", "done": True}); self.wfile.write(b"0\r\n\r\n")
        except (BrokenPipeError, ConnectionResetError): print("DROPPED an outdated answer", flush=True)
ThreadingHTTPServer(("127.0.0.1", 8899), H).serve_forever()
