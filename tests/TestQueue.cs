// Queue, pause, game detection, GameNativePC list, sounds and history. Run with tests/test_queue.sh
using System; using System.IO; using System.Threading; using System.Collections.Generic;
static class T {
  static List<string> fails = new List<string>();
  static void Ok(bool c, string m) { Console.WriteLine((c ? "ok   " : "FAIL ") + m); if (!c) fails.Add(m); }
  static void W(string p, int n) { Directory.CreateDirectory(Path.GetDirectoryName(p)); var b = new byte[n]; new Random(n).NextBytes(b); File.WriteAllBytes(p, b); }
  static bool Same(string a, string b) { if (!File.Exists(b)) return false; var x = File.ReadAllBytes(a); var y = File.ReadAllBytes(b); if (x.Length != y.Length) return false; for (int i = 0; i < x.Length; i++) if (x[i] != y[i]) return false; return true; }
  static void Pe(string p, int machine) { Directory.CreateDirectory(Path.GetDirectoryName(p)); var b = new byte[512]; b[0]=0x4D; b[1]=0x5A; b[0x3C]=0x80; b[0x80]=0x50; b[0x81]=0x45; b[0x84]=(byte)machine; b[0x85]=(byte)(machine>>8); File.WriteAllBytes(p, b); }
  static string Name(string dir, out string kind) { string n, pr; long by; int f; Game.Look(dir, out n, out by, out f, out kind, out pr); Program = pr; return n; }
  static string Program = "";
  static int Main(string[] a) {
    string t = a[0], sd = a[1], kind;
    // detection
    Pe(t+"/g1/Venba/Venba.exe", 0x14C); Pe(t+"/g1/Venba/UnityCrashHandler32.exe", 0x14C);
    Directory.CreateDirectory(t+"/g1/Venba/Venba_Data"); File.WriteAllText(t+"/g1/Venba/Venba_Data/app.info", "Visai\nVenba");
    Ok(Name(t+"/g1/Venba", out kind) == "Venba" && kind == "jogo de PC 32 bits", "Unity 32-bit game: " + kind);
    Pe(t+"/g2/pasta/Fate.exe", 0x14C);
    File.WriteAllText(t+"/g2/pasta/goggame-2.info", "{\"gameId\":\"2\",\"name\":\"Some DLC\",\"rootGameId\":\"1\"}");
    File.WriteAllText(t+"/g2/pasta/goggame-1.info", "{\"gameId\":\"1\",\"name\":\"FATE: The Traitor Soul\",\"rootGameId\":\"1\"}");
    Ok(Name(t+"/g2/pasta", out kind) == "FATE The Traitor Soul", "GOG name, cleaned for the card");
    Pe(t+"/g3/Win64/Dale.exe", 0x8664); Pe(t+"/g3/Win64/unins000.exe", 0x14C);
    Ok(Name(t+"/g3/Win64", out kind) == "Dale" && kind == "jogo de PC 64 bits", "generic folder takes the exe name");
    W(t+"/g4/Fotos/a.jpg", 100);
    Ok(Name(t+"/g4/Fotos", out kind) == "Fotos" && kind.StartsWith("sem .exe"), "folder without exe");
    Ok(Game.Clean("a<b>:  c?. ") == "a b c", "clean name: '" + Game.Clean("a<b>:  c?. ") + "'");

    // queue: three games, two with the same folder name, one added while running
    W(t+"/q/um/Jogo/a.bin", 30000000); W(t+"/q/dois/Jogo/b.bin", 9000000); W(t+"/q/tres/Outro/c.bin", 5000000);
    var q = new Transfers();
    var j1 = q.Add(t+"/q/um/Jogo"); while (!j1.Ready) Thread.Sleep(10);
    var j2 = q.Add(t+"/q/dois/Jogo"); while (!j2.Ready) Thread.Sleep(10);
    Ok(j1.Name == "Jogo" && j2.Name == "Jogo 2", "same name gets a second folder: " + j2.Name);
    q.Rename(j2, "Meu: Jogo"); Ok(j2.Name == "Meu Jogo", "rename: " + j2.Name);
    q.Add(t+"/q/um/Jogo"); Ok(q.Jobs.Count == 2, "same folder twice stays once");
    var wrong = new SwitchLink("127.0.0.1", "9999");
    string r = q.Run(wrong, delegate { });
    Ok(r.StartsWith("ERRO") && j1.State == JobState.Waiting && j2.State == JobState.Waiting, "wrong code stops the queue at once: " + r);

    // pause in the middle of the first game
    var link = new SwitchLink("127.0.0.1", "1234");
    long atPause = -1; bool pausedOnce = false; Job j3 = null;
    string result = null;
    var th = new Thread(delegate() { result = q.Run(link, delegate(string s, long d, long all) {
        if (!pausedOnce && d > 0) { pausedOnce = true; atPause = d; link.Paused = true; j3 = q.Add(t+"/q/tres/Outro"); } }); });
    th.Start();
    while (!pausedOnce) Thread.Sleep(10);
    Thread.Sleep(1500);
    long held = j1.Sent;
    var part = new FileInfo(sd+"/Jogo/a.bin.part"); long size1 = part.Length; Thread.Sleep(12000); part.Refresh();
    Ok(part.Length == size1 && size1 < 30000000 && j1.Sent == held && th.IsAlive, "paused for 13 s: nothing moves (" + size1 + " bytes on the card)");
    link.Paused = false;
    th.Join(60000);
    Ok(result != null && result.StartsWith("Pronto: 3 jogos"), "resumes and finishes the queue: " + result);
    Ok(Same(t+"/q/um/Jogo/a.bin", sd+"/Jogo/a.bin") && Same(t+"/q/dois/Jogo/b.bin", sd+"/Meu Jogo/b.bin") && Same(t+"/q/tres/Outro/c.bin", sd+"/Outro/c.bin"), "all files identical, in the right folders");
    Ok(j1.State == JobState.Done && j2.State == JobState.Done && j3.State == JobState.Done, "three jobs done");

    // one failing game does not stop the others
    var q2 = new Transfers();
    Directory.CreateDirectory(t+"/q/vazia");
    var e = q2.Add(t+"/q/vazia"); var f = q2.Add(t+"/q/tres/Outro");
    r = q2.Run(new SwitchLink("127.0.0.1", "1234"), delegate { });
    Ok(r.StartsWith("ERRO: 1 de 2") && e.State == JobState.Failed && f.State == JobState.Done, "empty folder fails, the next still goes: " + r);

    // cancel while paused
    var q3 = new Transfers(); var c = q3.Add(t+"/q/um/Jogo"); while (!c.Ready) Thread.Sleep(10);
    q3.Rename(c, "Cancelado");
    var l3 = new SwitchLink("127.0.0.1", "1234"); l3.Paused = true; string r3 = null;
    var t3 = new Thread(delegate() { r3 = q3.Run(l3, delegate { }); }); t3.Start(); Thread.Sleep(600); l3.Cancel = true; t3.Join(5000);
    Ok(r3 != null && r3.Contains("Cancelado") && c.State == JobState.Waiting, "cancel while paused: " + r3);
        Ok(Sfx.Wave(Snd.Done) != null && Sfx.Wave(Snd.Error) != null && Sfx.Wave(Snd.Tick).Length == 3884 && Sfx.Wave(Snd.Exit).Length == 32684, "sounds are inside the program");
    // GameNativePC list
    string list = sd + "/wine/games.txt";
    Directory.CreateDirectory(sd + "/wine");
    File.WriteAllText(list, "# comment\nOld Game|/GameNativePC-NX2/games/old/old.exe|/c.jpg|X=1");
    Pe(t+"/q/pc/My Game/bin/run.exe", 0x8664);
    for (int i = 0; i < 2; i++) {
      var q5 = new Transfers(); var g5 = q5.Add(t+"/q/pc/My Game"); while (!g5.Ready) Thread.Sleep(10);
      var r5 = q5.Run(new SwitchLink("127.0.0.1", "1234"), delegate { });
      Ok(r5.Contains("na lista do GameNativePC"), "listed: " + r5);
    }
    var lines = File.ReadAllLines(list);
    Ok(lines.Length == 3 && lines[1].StartsWith("Old Game|") && lines[2] == "My Game|" + sd + "/My Game/bin/run.exe||", "one new line, old ones kept: " + lines[lines.Length-1]);
    var full = new List<string>(); for (int i = 0; i < 32; i++) full.Add("g" + i + "|/x/" + i + ".exe||"); File.WriteAllLines(list, full.ToArray());
    var q6 = new Transfers(); var g6 = q6.Add(t+"/q/pc/My Game"); while (!g6.Ready) Thread.Sleep(10); q6.Rename(g6, "Outro Nome");
    var r6 = q6.Run(new SwitchLink("127.0.0.1", "1234"), delegate { });
    Ok(r6.Contains("cheia") && File.ReadAllLines(list).Length == 32, "full list is left alone: " + r6);
    int ticks = 0; var q4 = new Transfers(); var k4 = q4.Add(t+"/q/tres/Outro"); q4.Rename(k4, "Tique");
    var l4 = new SwitchLink("127.0.0.1", "1234"); l4.Arrived = delegate { ticks++; }; q4.Run(l4, delegate { });
    k4.State = JobState.Waiting; q4.Run(l4, delegate { });
    Ok(ticks == 1, "tick only for a file that was really sent: " + ticks);
    var q7 = new Transfers(); q7.HistoryFile = t+"/hist.txt"; q7.Add(t+"/q/vazia"); q7.Add(t+"/q/tres/Outro");
    q7.Run(new SwitchLink("127.0.0.1", "1234"), delegate { });
    var h = History.Read(t+"/hist.txt");
    Ok(h.Count == 2 && h[0][1] == "Outro" && h[0][4] == "ok" && h[0][2] == "5000000" && h[1][4] == "Pasta vazia", "history, newest first");
    // picture of the window
    var form = new MainForm(); form.ShowInTaskbar = false; form.Show(); form.Pick(new string[] { t+"/q/tres/Outro", t+"/q/um/Jogo", t+"/g2/pasta" }); Thread.Sleep(800); System.Windows.Forms.Application.DoEvents();
    var bmp = new System.Drawing.Bitmap(form.ClientSize.Width, form.ClientSize.Height); form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, form.Width, form.Height)); bmp.Save(t+"/window.png");
    return fails.Count == 0 ? 0 : 1;
  }
}
