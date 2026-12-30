import ftplib, io, os, shutil, subprocess, tempfile, time, hashlib, threading

root = tempfile.mkdtemp(); os.mkdir(root + "/card"); card = root + "/card"
open(root + "/outside.txt", "w").write("x")
srv = subprocess.Popen([os.environ.get("FTPD", "/tmp/ftpd"), card, "2137"]); time.sleep(0.4)
bad = 0
def check(name, cond):
    global bad; bad += not cond; print("ok  " if cond else "FAIL", name)
def login(pw="4827"):
    f = ftplib.FTP(); f.connect("127.0.0.1", 2137, timeout=20); f.login("linkpc", pw); return f
def refused(fn):
    try: fn(); return False
    except ftplib.all_errors: return True
try:
    f = login(); check("login", True)
    f.mkd("/switch"); f.cwd("switch"); check("mkdir+cwd", f.pwd() == "/switch")
    data = os.urandom(9_000_123)
    f.storbinary("STOR jogo com espaco.bin", io.BytesIO(data))
    check("upload identical", open(card + "/switch/jogo com espaco.bin", "rb").read() == data)
    got = io.BytesIO(); f.retrbinary("RETR jogo com espaco.bin", got.write); check("download identical", got.getvalue() == data)
    got = io.BytesIO(); f.retrbinary("RETR jogo com espaco.bin", got.write, rest=1000000); check("resume download", got.getvalue() == data[1000000:])
    f.storbinary("STOR jogo com espaco.bin", io.BytesIO(data[5_000_000:]), rest=5_000_000)
    check("resume upload", open(card + "/switch/jogo com espaco.bin", "rb").read() == data)
    check("size", f.size("jogo com espaco.bin") == len(data))
    lines = []; f.retrlines("LIST", lines.append); check("LIST", len(lines) == 1 and lines[0].endswith("jogo com espaco.bin"))
    check("NLST", f.nlst() == ["jogo com espaco.bin"])
    check("MLSD", [n for n, _ in f.mlsd()] == ["jogo com espaco.bin"])
    # a folder without a date of its own (as on the Switch) shows the newest file inside
    os.mkdir(card + "/switch/pasta"); open(card + "/switch/pasta/a", "w").write("a"); os.utime(card + "/switch/pasta/a", (1800000000,) * 2); os.utime(card + "/switch/pasta", (0, 0))
    facts = dict(f.mlsd())["pasta"]; check("folder date from its files", facts["modify"].startswith("2027"))
    shutil.rmtree(card + "/switch/pasta")
    f.rename("jogo com espaco.bin", "novo.bin"); check("rename", os.path.exists(card + "/switch/novo.bin"))
    f.cwd("/"); f.cwd("../../.."); check("cannot go above root", f.pwd() == "/")
    check("cannot read outside", refused(lambda: f.retrbinary("RETR ../outside.txt", lambda b: None)))
    f.storbinary("STOR ../../escape.txt", io.BytesIO(b"a")); check("write stays inside", os.path.exists(card + "/escape.txt") and not os.path.exists(root + "/escape.txt"))
    check("non-empty folder not removed", refused(lambda: f.rmd("/switch")))
    f.delete("/switch/novo.bin"); f.rmd("/switch"); check("delete", not os.path.exists(card + "/switch"))
    f.set_pasv(True); g = login(); check("two clients at once", g.pwd() == "/" and f.pwd() == "/")
    g.quit(); f.quit()
    c = subprocess.run(["curl", "-s", "--user", "linkpc:4827", "ftp://127.0.0.1:2137/escape.txt"], capture_output=True, timeout=20)
    check("curl download", c.stdout == b"a")
    c = subprocess.run(["curl", "-s", "-m", "20", "-T", root + "/outside.txt", "--user", "linkpc:4827", "ftp://127.0.0.1:2137/sobe.txt"])
    check("curl upload", c.returncode == 0 and open(card + "/sobe.txt").read() == "x")
    h = ftplib.FTP(); h.connect("127.0.0.1", 2137, timeout=20); check("no command before login", refused(lambda: h.pwd()))
    check("anonymous refused", refused(lambda: login("anonymous@")))
    for i in range(5): refused(lambda: login("0000"))
    check("locked after 5 wrong codes", refused(login))
finally:
    srv.kill(); shutil.rmtree(root)
print("FALHAS:", bad)
