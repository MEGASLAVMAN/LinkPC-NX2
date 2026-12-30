"""The connection is cut twice and frozen once in the middle of a send; DropLink must finish by itself."""
import os, shutil, socket, subprocess, sys, tempfile, threading, time
t = tempfile.mkdtemp(); sd = t + "/sd/"; src = t + "/Grande"; os.makedirs(sd); os.makedirs(src)
data = os.urandom(90_000_000); open(src + "/a.pak", "wb").write(data); open(src + "/b.txt", "wb").write(b"fim")
subprocess.run(["cc", "-Wall", "-O2", "-o", t + "/srv", "tests/test_server.c", "switch/source/server.c", "switch/source/sha.c"], check=True)
subprocess.run(["mcs", "-langversion:5", "-out:" + t + "/d.exe", "-r:System.Windows.Forms.dll", "-r:System.Drawing.dll", "pc/DropLink.cs"], check=True)
srv = subprocess.Popen([t + "/srv", sd, "8767"]); time.sleep(0.3)
plan = [("cut", 20_000_000), ("freeze", 20_000_000), ("cut", 15_000_000)]; log = []
def pump(a, b, limit, kind):
    n = 0
    try:
        while True:
            d = a.recv(65536)
            if not d: break
            b.sendall(d); n += len(d)
            if limit and n >= limit:
                log.append(kind)
                if kind == "freeze": time.sleep(14)
                break
    except OSError: pass
    for s in (a, b):
        try: s.shutdown(socket.SHUT_RDWR)
        except OSError: pass
def proxy():
    l = socket.socket(); l.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1); l.bind(("127.0.0.1", 8766)); l.listen(8)
    while True:
        c, _ = l.accept(); head = c.recv(65536, socket.MSG_PEEK)
        kind, limit = plan.pop(0) if plan else (None, 0)
        s = socket.create_connection(("127.0.0.1", 8767))
        threading.Thread(target=pump, args=(c, s, limit, kind), daemon=True).start()
        threading.Thread(target=pump, args=(s, c, 0, None), daemon=True).start()
threading.Thread(target=proxy, daemon=True).start(); time.sleep(0.3)
start = time.time()
r = subprocess.run(["mono", t + "/d.exe", "127.0.0.1", "1234", src], capture_output=True, text=True, timeout=150).stdout.strip()
good = r.startswith("Pronto") and open(sd + "Grande/a.pak", "rb").read() == data and open(sd + "Grande/b.txt", "rb").read() == b"fim"
print("interruptions:", log, " result:", r, " took %.0f s" % (time.time() - start))
print("ok   finished by itself, files identical" if good else "FAIL")
srv.kill(); shutil.rmtree(t); sys.exit(0 if good else 1)
