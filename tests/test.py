"""PC end-to-end test: real DropLink (under mono) against the real server code."""
import hashlib, http.client, os, shutil, socket, subprocess, sys, tempfile, threading, time
from urllib.parse import quote
t = tempfile.mkdtemp(); sd = t + "/sd/"; src = t + "/Meu Jogo ção"
os.makedirs(sd); os.makedirs(src + "/Data/sub dir")
files = {"game.exe": os.urandom(21_000_000), "Data/level 0.bin": os.urandom(4 << 20), "Data/sub dir/vazio.txt": b""}
for k, v in files.items(): open(src + "/" + k, "wb").write(v)
subprocess.run(["cc", "-Wall", "-Wextra", "-O1", "-g", "-fsanitize=address,undefined", "-o", t + "/srv",
                "tests/test_server.c", "switch/source/server.c", "switch/source/sha.c"], check=True)
exe = t + "/DropLink.exe"
subprocess.run(["mcs", "-langversion:5", "-warn:4", "-out:" + exe, "-r:System.Windows.Forms.dll", "-r:System.Drawing.dll", "pc/DropLink.cs"], check=True)
failed = []
def ok(c, m):
    print(("ok   " if c else "FAIL ") + m)
    if not c: failed.append(m)
def send(pin="1234"):
    return subprocess.run(["mono", exe, "127.0.0.1", pin, src], capture_output=True, text=True, timeout=200).stdout.strip()
def same(): return all(open(sd + "Meu Jogo ção/" + k, "rb").read() == v for k, v in files.items()) and not any(f.endswith(".part") for _, _, fs in os.walk(sd) for f in fs)
def req(method, url, pin="1234", body=None, extra={}, port=8766):
    c = http.client.HTTPConnection("127.0.0.1", port, timeout=20)
    c.request(method, url, body=body, headers={"X-Pin": pin, "X-Proto": "2", **extra}); r = c.getresponse(); return r.status, r.read().decode()

srv = subprocess.Popen([t + "/srv", sd])
time.sleep(0.5)
try:
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); u.settimeout(3); u.sendto(b"DROPLINK?", ("127.0.0.1", 8766))
    ok(u.recv(64).startswith(b"LINKPC-NX2 "), "answers discovery")
    r = send(); ok(r.startswith("Pronto"), r); ok(same(), "folder arrives identical")
    ok(send().startswith("Pronto") and same(), "second send verifies and keeps what is there")
    p = sd + "Meu Jogo ção/game.exe"
    d = bytearray(files["game.exe"]); d[9_000_000] ^= 1; open(p, "wb").write(d)
    r = send(); ok(r.startswith("Pronto") and same(), "one damaged byte on the card is found and repaired")
    os.rename(p, p + ".part"); os.truncate(p + ".part", 9_500_000)
    ok(send().startswith("Pronto") and same(), "resumes a partial file")
    rel = quote("Meu Jogo ção/x.bin")
    req("POST", "/open?p=%s&total=1000" % rel)
    s, b = req("PUT", "/block?p=%s&off=0" % rel, body=b"A" * 1000, extra={"X-Sha256": "0" * 64})
    ok(s == 422 and os.path.getsize(sd + "Meu Jogo ção/x.bin.part") == 0, "a block with the wrong hash is not written")
    good = hashlib.sha256(b"A" * 1000).hexdigest()
    ok(req("PUT", "/block?p=%s&off=0" % rel, body=b"A" * 1000, extra={"X-Sha256": good})[0] == 200
       and req("GET", "/hashes?p=%s&from=0&n=1" % rel)[1].strip() == good, "hash read back from the card matches")
    os.remove(sd + "Meu Jogo ção/x.bin.part")
    for bad in ["../x", "a/../../x", "/etc/x", "a//b", "sdmc:/x", "a/..", "a\\b"]:
        ok(req("POST", "/open?p=%s&total=1" % quote(bad))[0] == 400 and req("POST", "/hello", body=("1\t" + bad + "\n").encode())[0] == 400, "rejects " + repr(bad))
    s, b = req("POST", "/hello", body=b"999999999999999999\tbig.bin\n"); ok(s == 507, "handshake refuses when it does not fit: " + b)
    s, b = req("GET", "/done", extra={"X-Proto": "1"}); ok(s == 426, "refuses another version: " + b)
    r = send("9999"); ok("Código errado" in r, r)
    for i in range(4): req("GET", "/done", "0000")
    r = send(); ok("Bloqueado" in r, r)
    ok(srv.poll() is None, "server still running")
finally:
    srv.kill(); shutil.rmtree(t)
sys.exit(1 if failed else 0)
