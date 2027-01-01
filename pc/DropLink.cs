// DropLink - the PC side of LinkPC NX2: sends a game folder straight to the Switch 2 over the local network.
// Single exe: built with the C# compiler that ships with Windows (see build.bat).
// Window: run it.   Command line: DropLink.exe SWITCH_IP CODE FOLDER_OR_FILE [LOG_FILE]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Media;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("DropLink")]
[assembly: System.Reflection.AssemblyProduct("LinkPC NX2")]
[assembly: System.Reflection.AssemblyCompany("MEGASLAVMAN")]
[assembly: System.Reflection.AssemblyVersion("0.3.0.0")]

class LinkError : Exception { public LinkError(string m) : base(m) { } }

// nothing else can be sent either: wrong code, locked or another version
class FatalError : LinkError { public FatalError(string m) : base(m) { } }

delegate void Report(string text, long done, long total);

class SwitchError : IOException { public SwitchError(string m) : base(m) { } } // the Switch answered with an error

class SwitchLink
{
    public const int Port = 8766;
    readonly string pin;
    string ip;
    public volatile bool Cancel, Paused;
    public Action Arrived; // a file that had something to send is now on the card
    public string Listed = ""; // what LinkPC did with GameNativePC's list on the last game
    public SwitchLink(string ip, string pin) { this.ip = ip.Trim(); this.pin = pin.Trim(); }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    // keeps Windows from sleeping while this thread is sending
    static void KeepPcAwake(bool on)
    {
        try { SetThreadExecutionState(on ? 0x80000001u : 0x80000000u); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    const int Proto = 2, Block = 4 << 20;
    TcpClient client;
    NetworkStream stream;

    void Close()
    {
        if (client != null) client.Close();
        client = null;
        stream = null;
    }

    // one connection is kept for the whole game
    void Connect()
    {
        if (client != null) return;
        TcpClient c = new TcpClient(AddressFamily.InterNetwork);
        c.SendBufferSize = 1 << 20;
        IAsyncResult r = c.BeginConnect(ip, Port, null, null);
        if (!r.AsyncWaitHandle.WaitOne(5000)) { c.Close(); throw new IOException("sem resposta do Switch"); }
        c.EndConnect(r);
        c.SendTimeout = 15000;
        c.ReceiveTimeout = 30000;
        c.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        client = c;
        stream = c.GetStream();
    }

    static string Escape(string rel) { return Uri.EscapeDataString(rel).Replace("%2F", "/"); }

    string ReadLine()
    {
        StringBuilder b = new StringBuilder();
        int c;
        while ((c = stream.ReadByte()) != '\n')
        {
            if (c < 0 || b.Length > 4096) throw new IOException("o Switch fechou a conexão");
            if (c != '\r') b.Append((char)c);
        }
        return b.ToString();
    }

    // returns the body of a 200 answer
    string Answer()
    {
        string first = ReadLine();
        if (first.Length < 12) throw new IOException("resposta incompleta");
        string status = first.Substring(9, 3), line;
        int length = 0;
        bool keep = false;
        while ((line = ReadLine()).Length > 0)
        {
            if (line.StartsWith("Content-Length:")) length = int.Parse(line.Substring(15).Trim());
            if (line == "Connection: keep-alive") keep = true;
        }
        byte[] data = new byte[length];
        for (int got = 0, n; got < length; got += n)
            if ((n = stream.Read(data, got, length - got)) <= 0) throw new IOException("o Switch fechou a conexão");
        string body = Encoding.UTF8.GetString(data).Trim();
        if (!keep) Close();
        if (status == "200") return body;
        if (status == "401" || status == "403" || status == "426")
            throw new FatalError(char.ToUpper(body[0]) + body.Substring(1));
        if (status == "507") throw new LinkError(char.ToUpper(body[0]) + body.Substring(1));
        throw new SwitchError(body);
    }

    string Call(string method, string url, byte[] body, int length, string headers)
    {
        try
        {
            Connect();
            string h = method + " " + url + " HTTP/1.1\r\nHost: " + ip + "\r\nX-Pin: " + pin + "\r\nX-Proto: " + Proto + "\r\n" + headers;
            h += "Content-Length: " + length + "\r\n\r\n";
            byte[] head = Encoding.ASCII.GetBytes(h);
            stream.Write(head, 0, head.Length);
            try
            {
                for (int sent = 0, n; sent < length; sent += n)
                {
                    if (Cancel) throw new LinkError(Cancelled);
                    n = Math.Min(1 << 18, length - sent);
                    stream.Write(body, sent, n);
                }
            }
            catch (IOException)
            {
                Answer(); // the Switch may have said why before closing
                throw;
            }
            return Answer();
        }
        catch (SwitchError) { throw; }
        catch (Exception) { Close(); throw; }
    }

    // Holds the sending thread between two blocks while paused. The connection is closed (the Switch
    // would drop an idle one anyway) and what was already sent stays counted.
    void Gate()
    {
        if (Cancel) throw new LinkError(Cancelled);
        if (!Paused) return;
        try { Call("GET", "/pause", null, 0, ""); } // only so the Switch can show it
        catch (IOException) { }
        catch (SocketException) { }
        Close();
        KeepPcAwake(false);
        while (Paused && !Cancel) Thread.Sleep(100);
        KeepPcAwake(true);
        if (Cancel) throw new LinkError(Cancelled);
    }

    const string Cancelled = "Cancelado. Enviando de novo, continua de onde parou.";

    static long Field(string body, string key)
    {
        foreach (string line in body.Split('\n'))
            if (line.StartsWith(key + "=")) return long.Parse(line.Substring(key.Length + 1).Trim());
        throw new SwitchError("resposta sem " + key);
    }

    static string Sha(byte[] data, int length)
    {
        using (SHA256 h = SHA256.Create())
        {
            StringBuilder b = new StringBuilder(64);
            foreach (byte x in h.ComputeHash(data, 0, length)) b.Append(x.ToString("x2"));
            return b.ToString();
        }
    }

    // Finds the Switch: asks the last address and the broadcast ones, then every address of the
    // local networks one by one, because some networks and firewalls drop broadcasts.
    public static string Find(string last)
    {
        using (UdpClient u = new UdpClient(AddressFamily.InterNetwork))
        {
            u.EnableBroadcast = true;
            // Windows would otherwise fail the next receive after a "port unreachable" from another machine
            try { u.Client.IOControl(-1744830452, new byte[4], null); }
            catch (Exception) { }
            byte[] hello = Encoding.ASCII.GetBytes("DROPLINK?");
            List<IPAddress> targets = new List<IPAddress>(), each = new List<IPAddress>();
            IPAddress known;
            if (last != null && IPAddress.TryParse(last, out known)) targets.Add(known);
            targets.Add(IPAddress.Broadcast);
            try
            {
                foreach (NetworkInterface a in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (a.OperationalStatus != OperationalStatus.Up || a.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation i in a.GetIPProperties().UnicastAddresses)
                    {
                        if (i.Address.AddressFamily != AddressFamily.InterNetwork || i.IPv4Mask == null) continue;
                        byte[] ip = i.Address.GetAddressBytes(), mask = i.IPv4Mask.GetAddressBytes();
                        bool home = ip[0] == 192 && ip[1] == 168 || ip[0] == 10 || ip[0] == 172 && ip[1] >= 16 && ip[1] < 32;
                        for (int k = 0; k < 4; k++) ip[k] |= (byte)~mask[k];
                        targets.Add(new IPAddress(ip));
                        if (!home) continue;
                        byte[] one = i.Address.GetAddressBytes();
                        for (int h = 1; h < 255; h++) { one[3] = (byte)h; each.Add(new IPAddress(one)); }
                    }
                }
            }
            catch (NetworkInformationException) { }
            for (int round = 0; round < 2; round++)
            {
                foreach (IPAddress t in round == 0 ? targets : each)
                    try { u.Send(hello, hello.Length, new IPEndPoint(t, Port)); }
                    catch (SocketException) { }
                u.Client.ReceiveTimeout = round == 0 ? 500 : 1200;
                try
                {
                    for (int k = 0; k < 8; k++)
                    {
                        IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        byte[] r = u.Receive(ref from);
                        if (Encoding.ASCII.GetString(r).StartsWith("LINKPC-NX2 ")) return from.Address.ToString();
                    }
                }
                catch (SocketException) { }
            }
            return null;
        }
    }


    class Item { public string Path, Rel; public long Size; }

    // what is known about the file being sent; kept across reconnections
    class State
    {
        public bool Wrote; // at least one block had to be sent
        public Dictionary<int, string> Hash = new Dictionary<int, string>(); // computed on the PC
        public HashSet<int> Good = new HashSet<int>();                       // confirmed by reading the card
        public HashSet<int> Sent = new HashSet<int>();                       // accepted, not yet read back
        public int Bad;
    }

    int ReadBlock(Item item, int k, byte[] buffer, State state)
    {
        int length = (int)Math.Min(Block, item.Size - (long)k * Block);
        try
        {
            using (FileStream f = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                if (f.Length != item.Size) throw new LinkError("O arquivo mudou no PC: " + item.Rel);
                f.Seek((long)k * Block, SeekOrigin.Begin);
                for (int got = 0, n; got < length; got += n)
                    if ((n = f.Read(buffer, got, length - got)) <= 0) throw new LinkError("O arquivo mudou no PC: " + item.Rel);
            }
        }
        catch (LinkError) { throw; }
        catch (IOException e) { throw new LinkError("Não consegui ler " + item.Path + ": " + e.Message); }
        state.Hash[k] = Sha(buffer, length);
        return length;
    }

    // compares blocks on the card with the file on the PC; matching ones become Good
    void Check(Item item, List<int> blocks, byte[] buffer, State state, Action<string> step)
    {
        for (int i = 0; i < blocks.Count; )
        {
            Gate();
            int from = blocks[i], n = 1;
            while (i + n < blocks.Count && n < 16 && blocks[i + n] == from + n) n++;
            string[] theirs = Call("GET", "/hashes?p=" + Escape(item.Rel) + "&from=" + from + "&n=" + n, null, 0, "").Split('\n');
            for (int k = from; k < from + n; k++)
            {
                if (!state.Hash.ContainsKey(k)) ReadBlock(item, k, buffer, state);
                state.Sent.Remove(k);
                if (k - from < theirs.Length && theirs[k - from].Trim() == state.Hash[k]) state.Good.Add(k);
            }
            i += n;
            step("Verificando");
        }
    }

    void SendFile(Item item, string extra, State state, byte[] buffer, Action<string, long> progress)
    {
        int blocks = (int)((item.Size + Block - 1) / Block);
        string p = "?p=" + Escape(item.Rel);
        long have = Field(Call("POST", "/open" + p + "&total=" + item.Size + extra, null, 0, ""), "have");
        Func<long> confirmed = delegate { return Math.Min(item.Size, (long)(state.Good.Count + state.Sent.Count) * Block); };

        // resuming: what is already on the card is checked before it is trusted
        List<int> old = new List<int>();
        for (int k = 0; k < blocks; k++)
            if (!state.Good.Contains(k) && !state.Sent.Contains(k) && Math.Min(item.Size, (long)(k + 1) * Block) <= have) old.Add(k);
        Check(item, old, buffer, state, delegate(string what) { progress(what, confirmed()); });

        for (int round = 0; ; round++)
        {
            for (int k = 0; k < blocks; k++)
            {
                if (state.Good.Contains(k) || state.Sent.Contains(k)) continue;
                Gate();
                int length = ReadBlock(item, k, buffer, state);
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        Call("PUT", "/block" + p + "&off=" + (long)k * Block, buffer, length, "X-Sha256: " + state.Hash[k] + "\r\n");
                        break;
                    }
                    catch (SwitchError) { if (attempt == 3 || client == null) throw; } // damaged on the way: only this block again
                }
                state.Sent.Add(k);
                state.Wrote = true;
                progress("Enviando", confirmed());
            }
            List<int> fresh = new List<int>(state.Sent);
            fresh.Sort();
            Check(item, fresh, buffer, state, delegate(string what) { progress(what, confirmed()); });
            if (state.Good.Count == blocks) break;
            state.Bad += blocks - state.Good.Count;
            if (round == 3) throw new LinkError("O cartão grava errado este arquivo: " + item.Rel);
        }
        Call("POST", "/commit" + p + "&total=" + item.Size, null, 0, "");
        if (state.Wrote && Arrived != null) Arrived();
    }

    // Runs one exchange with the Switch, trying again for as long as the network is down.
    // Only answers that are errors give up, after 8 in a row.
    void Retry(Action action, Report report, long done, long total, Func<long> moved)
    {
        int errors = 0, tries = 0;
        long last = -1;
        while (true)
        {
            Gate();
            try { action(); return; }
            catch (Exception e)
            {
                if (!(e is IOException || e is SocketException)) throw;
                long now = moved();
                if (now > last) { errors = 0; last = now; }
                if (e is SwitchError && ++errors >= 8) throw new LinkError(e.Message);
                tries++;
                report("Reconectando... (" + e.Message + ")", done + now, total);
                for (int i = 0; i < Math.Min(tries, 6) && !Cancel; i++) Thread.Sleep(500);
                if (!(e is SwitchError) && tries % 4 == 0)
                {
                    string other = null;
                    try { other = Find(ip); } // the Switch may have got a new address
                    catch (SocketException) { }
                    if (other != null) ip = other;
                }
            }
        }
    }

    static List<Item> List(string source, string name)
    {
        source = System.IO.Path.GetFullPath(source).TrimEnd('\\', '/');
        List<Item> items = new List<Item>();
        if (File.Exists(source))
        {
            items.Add(new Item { Path = source, Rel = System.IO.Path.GetFileName(source), Size = new FileInfo(source).Length });
            return items;
        }
        string top = System.IO.Path.GetFileName(source);
        if (name != null) top = name;
        if (top.Length == 0 || top.EndsWith(":")) top = "jogo";
        string[] files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
            items.Add(new Item { Path = file, Rel = top + "/" + file.Substring(source.Length + 1).Replace('\\', '/'), Size = new FileInfo(file).Length });
        return items;
    }

    // tells the Switch the queue is over, when its last game was not sent
    public void Finish()
    {
        try { Call("GET", "/done?more=0&failed=1", null, 0, ""); }
        finally { Close(); }
    }

    public string Send(string source, Report report) { return Send(source, null, 0, false, null, report); }

    // name: folder to create in games/ (null keeps the folder's own); more: games still in the queue;
    // failed: one before this did not go
    public string Send(string source, string name, int more, bool failed, string program, Report report)
    {
        List<Item> files = List(source, name);
        if (files.Count == 0) throw new LinkError("Pasta vazia");
        long total = 0, done = 0;
        StringBuilder list = new StringBuilder();
        foreach (Item i in files) { total += i.Size; list.Append(i.Size).Append('\t').Append(i.Rel).Append('\n'); }
        byte[] listing = Encoding.UTF8.GetBytes(list.ToString()), buffer = new byte[Block];
        KeepPcAwake(true);
        try
        {
            // handshake: nothing of the game is sent until the Switch accepts code, version, names and space
            report("Conferindo com o Switch...", 0, total);
            Retry(delegate { Call("POST", "/hello", listing, listing.Length, ""); }, report, 0, total, delegate { return 0; });
            Stopwatch clock = Stopwatch.StartNew();
            int bad = 0;
            for (int n = 0; n < files.Count; n++)
            {
                Item item = files[n];
                string label = (n + 1) + "/" + files.Count + "  " + item.Rel;
                string extra = "&n=" + (n + 1) + "&count=" + files.Count + "&gdone=" + done + "&gtotal=" + total;
                long before = done;
                State state = new State();
                Retry(delegate
                {
                    SendFile(item, extra, state, buffer, delegate(string what, long sent) { report(what + " " + label, before + sent, total); });
                }, report, before, total, delegate { return (long)(state.Good.Count + state.Sent.Count) * Block; });
                bad += state.Bad;
                done += item.Size;
                report(label, done, total);
            }
            string game = "", listed = "";
            if (program != null)
            {
                string top = files[0].Rel.Substring(0, files[0].Rel.IndexOf('/'));
                game = "&exe=" + Escape(top + "/" + program) + "&name=" + Escape(top);
            }
            Retry(delegate { listed = Call("GET", "/done?more=" + more + (failed ? "&failed=1" : "") + game, null, 0, "").Trim(); }, report, done, total, delegate { return 0; });
            Listed = listed == "listed" || listed == "already" ? "  ·  na lista do GameNativePC" : listed == "full" ? "  ·  lista do GameNativePC cheia" : "";
            return string.Format("Pronto: {0} arquivos, {1:0.0} MB em {2:0} s, conferidos por SHA-256{3}", files.Count, total / 1048576.0,
                clock.Elapsed.TotalSeconds, bad > 0 ? " (" + bad + " blocos reenviados)" : "") + Listed;
        }
        finally { Close(); KeepPcAwake(false); }
    }
}

// Looks at a dropped folder: is it a Windows game, and which name should it have in games/.
static class Game
{
    static readonly string[] NotTheGame = { "unins", "setup", "vc_redist", "vcredist", "dxsetup", "dxwebsetup", "unitycrashhandler", "crashreport", "crashpad", "crs-", "dotnet", "ndp4", "oalinst" };
    static readonly string[] Generic = { "bin", "win64", "win32", "x64", "x86", "game", "binaries", "release", "build", "windows", "windowsnoeditor", "shipping" };

    // a name the card accepts
    public static string Clean(string name)
    {
        StringBuilder b = new StringBuilder();
        foreach (char c in name ?? "")
        {
            char ok = c < 32 || "\\/:*?\"<>|".IndexOf(c) >= 0 ? ' ' : c;
            if (ok != ' ' || b.Length > 0 && b[b.Length - 1] != ' ') b.Append(ok);
        }
        string s = b.ToString();
        if (s.Length > 100) s = s.Substring(0, 100);
        return s.TrimEnd(' ', '.');
    }

    public static void Look(string path, out string name, out long bytes, out int files, out string kind, out string program)
    {
        program = null; // the game's exe, relative to the folder, with "/"
        bytes = 0;
        files = 0;
        if (File.Exists(path))
        {
            name = Path.GetFileName(path);
            bytes = new FileInfo(path).Length;
            files = 1;
            kind = "arquivo solto";
            return;
        }
        string root = Path.GetFullPath(path).TrimEnd('\\', '/'), best = null;
        long bestSize = 0;
        int bestRank = int.MaxValue;
        foreach (string f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
        {
            long size = new FileInfo(f).Length;
            bytes += size;
            files++;
            if (!f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            string exe = Path.GetFileName(f).ToLowerInvariant();
            if (Array.Exists(NotTheGame, delegate(string s) { return exe.StartsWith(s); })) continue;
            // the game is usually the exe nearest to the top, a Unity one, or the largest
            int depth = 0;
            foreach (char c in f.Substring(root.Length)) if (c == '/' || c == '\\') depth++;
            bool unity = Directory.Exists(f.Substring(0, f.Length - 4) + "_Data");
            int rank = depth * 2 - (unity ? 1 : 0);
            if (rank < bestRank || rank == bestRank && size > bestSize) { best = f; bestRank = rank; bestSize = size; }
        }
        string folder = Path.GetFileName(root);
        name = null;
        if (best == null) kind = "sem .exe: não é jogo de PC";
        else
        {
            int bits = Bits(best);
            program = best.Substring(root.Length + 1).Replace('\\', '/');
            kind = "jogo de PC" + (bits > 0 ? " " + bits + " bits" : "");
            name = Clean(GogName(root));
            if (name.Length == 0) name = Clean(UnityName(best));
            if (name.Length == 0 && Array.IndexOf(Generic, folder.ToLowerInvariant()) >= 0) name = Clean(Path.GetFileNameWithoutExtension(best));
        }
        if (string.IsNullOrEmpty(name)) name = Clean(folder);
        if (name.Length == 0) name = "jogo";
    }

    // GOG installs carry goggame-ID.info; the one of the game itself has gameId equal to rootGameId
    static string GogName(string root)
    {
        string first = null;
        foreach (string f in Directory.GetFiles(root, "goggame-*.info"))
        {
            string json = File.ReadAllText(f);
            Match n = Regex.Match(json, "\"name\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!n.Success) continue;
            string value = Regex.Unescape(n.Groups[1].Value);
            Match id = Regex.Match(json, "\"gameId\"\\s*:\\s*\"(\\d+)\""), top = Regex.Match(json, "\"rootGameId\"\\s*:\\s*\"(\\d+)\"");
            if (id.Success && top.Success && id.Groups[1].Value == top.Groups[1].Value) return value;
            if (first == null) first = value;
        }
        return first;
    }

    // Unity games say their product name in <exe>_Data/app.info
    static string UnityName(string exe)
    {
        string info = Path.Combine(exe.Substring(0, exe.Length - 4) + "_Data", "app.info");
        if (!File.Exists(info)) return null;
        string[] lines = File.ReadAllLines(info);
        return lines.Length > 1 ? lines[1] : null;
    }

    static int Bits(string exe)
    {
        try
        {
            using (BinaryReader r = new BinaryReader(File.OpenRead(exe)))
            {
                if (r.ReadUInt16() != 0x5A4D) return 0;
                r.BaseStream.Position = 0x3C;
                r.BaseStream.Position = r.ReadInt32();
                if (r.ReadUInt32() != 0x4550) return 0;
                int machine = r.ReadUInt16();
                return machine == 0x8664 ? 64 : machine == 0x14C ? 32 : 0;
            }
        }
        catch (IOException) { return 0; }
        catch (ArgumentException) { return 0; }
    }
}

enum JobState { Waiting, Sending, Done, Failed }

class Job
{
    public string Source, Name, Kind = "", Message = "", Program;
    public long Bytes, Sent, Total = 1;
    public int Files;
    public bool IsFile, Renamed;
    public volatile bool Ready; // the folder has been looked at
    public JobState State;
}

// What was sent, one line per game, in a file on the PC: date, name, bytes, seconds, "ok" or why not.
static class History
{
    public static void Add(string file, string name, long bytes, double seconds, string result)
    {
        if (file == null) return;
        string line = string.Join("\t", new string[] { DateTime.Now.ToString("yyyy-MM-dd HH:mm"), name.Replace('\t', ' '), bytes.ToString(),
            ((int)seconds).ToString(), result.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ') });
        try { File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8); }
        catch (IOException) { } // the history is never a reason to stop sending
        catch (UnauthorizedAccessException) { }
    }

    // newest first
    public static List<string[]> Read(string file)
    {
        List<string[]> entries = new List<string[]>();
        try
        {
            if (file != null && File.Exists(file))
                foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
                {
                    string[] f = line.Split('\t');
                    if (f.Length == 5) entries.Add(f);
                }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        entries.Reverse();
        return entries;
    }
}

// The queue of games. Jobs is only touched with lock(Jobs).
class Transfers
{
    public readonly List<Job> Jobs = new List<Job>();
    public string HistoryFile; // null: keep none

    public Job Add(string path)
    {
        string full = Path.GetFullPath(path).TrimEnd('\\', '/');
        Job job;
        lock (Jobs)
        {
            job = Jobs.Find(delegate(Job j) { return string.Equals(j.Source, full, StringComparison.OrdinalIgnoreCase); });
            if (job != null)
            {
                if (job.State != JobState.Sending) { job.State = JobState.Waiting; job.Message = ""; job.Sent = 0; }
                return job;
            }
            job = new Job { Source = full, Name = Path.GetFileName(full), IsFile = File.Exists(full) };
            if (job.Name.Length == 0) job.Name = "jogo";
            Jobs.Add(job);
        }
        Thread t = new Thread(delegate()
        {
            try
            {
                string name, kind, program;
                long bytes;
                int files;
                Game.Look(full, out name, out bytes, out files, out kind, out program);
                lock (Jobs)
                {
                    if (!job.Renamed) job.Name = job.IsFile ? name : Free(job, name);
                    job.Bytes = bytes;
                    job.Files = files;
                    job.Kind = kind;
                    job.Program = program;
                }
            }
            catch (Exception e) { lock (Jobs) job.Kind = e.Message; } // sending will report it
            job.Ready = true;
        });
        t.IsBackground = true;
        t.Start();
        return job;
    }

    // two games of the queue never share a folder
    string Free(Job job, string name)
    {
        string result = name;
        for (int n = 2; Jobs.Exists(delegate(Job j) { return j != job && string.Equals(j.Name, result, StringComparison.OrdinalIgnoreCase); }); n++)
            result = name + " " + n;
        return result;
    }

    public void Rename(Job job, string name)
    {
        name = Game.Clean(name);
        lock (Jobs)
        {
            if (name.Length == 0 || name == job.Name || job.IsFile || job.State == JobState.Sending || job.State == JobState.Done) return;
            job.Name = Free(job, name);
            job.Renamed = true;
        }
    }

    Job Next()
    {
        lock (Jobs) return Jobs.Find(delegate(Job j) { return j.State == JobState.Waiting; });
    }

    // Sends every waiting game, also the ones added while it runs. Returns "Pronto..." or "ERRO: ...".
    public string Run(SwitchLink link, Report report)
    {
        lock (Jobs)
            foreach (Job j in Jobs)
                if (j.State == JobState.Failed) { j.State = JobState.Waiting; j.Message = ""; j.Sent = 0; }
        int good = 0, failed = 0;
        bool unsaid = false; // the Switch has not heard that the queue ended
        long bytes = 0;
        string last = "", why = "";
        Stopwatch clock = Stopwatch.StartNew();
        for (Job job; (job = Next()) != null; )
        {
            while (!job.Ready && !link.Cancel) Thread.Sleep(50);
            string name;
            int more;
            lock (Jobs)
            {
                if (!Jobs.Contains(job)) continue;
                job.State = JobState.Sending;
                name = job.Name;
                more = Jobs.FindAll(delegate(Job j) { return j.State == JobState.Waiting; }).Count;
            }
            Stopwatch spent = Stopwatch.StartNew();
            try
            {
                Job now = job;
                last = link.Send(job.Source, job.IsFile ? null : name, more, failed > 0, job.Program, delegate(string s, long d, long all)
                {
                    lock (Jobs) { now.Sent = d; now.Total = Math.Max(all, 1); }
                    report(s, d, all);
                });
                lock (Jobs) { job.State = JobState.Done; job.Sent = job.Total; }
                History.Add(HistoryFile, job.IsFile ? job.Name : name, job.Bytes, spent.Elapsed.TotalSeconds, "ok");
                unsaid = false;
                good++;
                bytes += job.Bytes;
            }
            catch (Exception e)
            {
                bool stop = e is FatalError || link.Cancel;
                lock (Jobs)
                {
                    // after a stop the game stays in the queue: sending again continues it
                    job.State = stop ? JobState.Waiting : JobState.Failed;
                    job.Message = e.Message;
                }
                if (stop) return "ERRO: " + e.Message;
                History.Add(HistoryFile, job.IsFile ? job.Name : name, job.Bytes, spent.Elapsed.TotalSeconds, e.Message);
                failed++;
                unsaid = true;
                why = name + ": " + e.Message;
            }
        }
        if (failed > 0 && unsaid)
            try { link.Finish(); } // the last game failed: the Switch still has to know the queue ended
            catch (IOException) { }
            catch (SocketException) { }
            catch (LinkError) { }
        if (failed > 0) return "ERRO: " + (good + failed == 1 ? why : failed + " de " + (good + failed) + " falharam. " + why);
        if (good == 1) return last;
        return string.Format("Pronto: {0} jogos, {1:0.0} MB em {2:0} s, conferidos por SHA-256", good, bytes / 1048576.0, clock.Elapsed.TotalSeconds);
    }
}

// The app's sounds are the WAVs of pc/sounds, embedded by build.bat: the same ones LinkPC plays.
enum Snd { Done, Error, Add, Remove, Start, Stop, Exit, Tick }

static class Sfx
{
    static readonly string[] Files = { "som2-ding", "erro", "botao-R-aba-ftp", "botao-L-aba-transferencia",
        "botao-A-liga-ftp", "botao-A-desliga-ftp", "botao-mais-sair", "droplink-arquivo-recebido" };

    // null when the build left the sounds out (the tests)
    public static Stream Wave(Snd which) { return typeof(Sfx).Assembly.GetManifestResourceStream(Files[(int)which] + ".wav"); }

    static void Sync(Snd which)
    {
        try
        {
            using (Stream wave = Wave(which))
                if (wave != null)
                    using (SoundPlayer p = new SoundPlayer(wave)) p.PlaySync();
        }
        catch (Exception) { } // no sound device is not a problem
    }

    public static void Play(Snd which)
    {
        Thread t = new Thread(delegate() { Sync(which); });
        t.IsBackground = true;
        t.Start();
    }

    // for the closing window: a background thread would be cut off
    public static void PlayNow(Snd which) { Sync(which); }
}

class MainForm : Form
{
    static readonly string Settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DropLink.txt");
    static readonly Color Back = Color.FromArgb(24, 27, 37), TopBar = Color.FromArgb(15, 17, 25), Panel_ = Color.FromArgb(31, 36, 53),
        Field_ = Color.FromArgb(40, 44, 63), Cyan = Color.FromArgb(0, 221, 255), Pink = Color.FromArgb(255, 70, 170),
        Green = Color.FromArgb(34, 204, 122), Orange = Color.FromArgb(255, 170, 48), Red = Color.FromArgb(255, 84, 96),
        Grey = Color.FromArgb(52, 56, 76), Muted = Color.FromArgb(160, 166, 195), White = Color.White, Ink = Color.FromArgb(14, 18, 34);
    static readonly RectangleF DropBox = new RectangleF(40, 74, 820, 96), ListBox_ = new RectangleF(40, 180, 820, 212),
        IpBox = new RectangleF(40, 426, 390, 58), Bar = new RectangleF(40, 506, 820, 40),
        HistoryButton = new RectangleF(690, 14, 180, 36), CancelButton_ = new RectangleF(40, 626, 200, 56), PauseButton = new RectangleF(256, 626, 200, 56), SendButton = new RectangleF(560, 626, 300, 56);
    const int Rows = 5, RowHeight = 40, RowTop = 186;

    readonly TextBox ip = new TextBox(), pin = new TextBox(), editor = new TextBox();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly object gate = new object();
    readonly Transfers queue = new Transfers();
    readonly float scale = 1;
    string text = "", result, found;
    long done, total = 1, lastDone;
    DateTime lastTime = DateTime.Now;
    double speed, dash;
    volatile bool running, closing;
    bool typedIp, dragOver;
    int scroll;
    Job editing;
    List<string[]> history; // not null while it is on the screen instead of the queue
    Point mouse;
    SwitchLink current;

    public MainForm()
    {
        Text = "DropLink - LinkPC NX2";
        using (Stream art = typeof(MainForm).Assembly.GetManifestResourceStream("DropLink.ico"))
            if (art != null) Icon = new Icon(art); // all sizes: title bar and taskbar
        using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        scale = Math.Min(scale, Math.Min(area.Width / 930f, area.Height / 750f));
        BackColor = Back;
        DoubleBuffered = true;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(S(900), S(700));
        KeyPreview = true;

        Input(ip, 58, IpBox.Y + 14, 354, 22);
        ip.TabIndex = 0;
        ip.KeyPress += delegate { typedIp = true; };
        ip.TextChanged += delegate { Invalidate(); };
        // the code is typed into a box kept out of sight and painted as four tiles
        pin.MaxLength = 4;
        pin.SetBounds(-200, -200, 80, 20);
        pin.TabIndex = 1;
        pin.KeyPress += delegate(object s, KeyPressEventArgs e) { if (!char.IsDigit(e.KeyChar) && !char.IsControl(e.KeyChar)) e.Handled = true; };
        pin.TextChanged += delegate { pin.SelectionStart = pin.Text.Length; Invalidate(); };
        pin.GotFocus += delegate { Invalidate(); };
        pin.LostFocus += delegate { Invalidate(); };
        Controls.Add(pin);
        // the name of a game's folder, edited in place
        Input(editor, 80, RowTop, 300, 17);
        editor.Visible = false;
        editor.MaxLength = 100;
        editor.LostFocus += delegate { EndRename(true); };

        queue.HistoryFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DropLink-historico.txt");

        AllowDrop = true;
        AcceptDrop(this);
        AcceptDrop(ip);
        KeyDown += delegate(object s, KeyEventArgs e)
        {
            if (editor.Visible && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Escape))
            {
                e.SuppressKeyPress = true;
                EndRename(e.KeyCode == Keys.Enter);
                pin.Focus();
            }
            else if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; if (!running) Begin_(); }
        };

        try
        {
            ip.Text = File.ReadAllText(Settings).Trim();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        timer.Interval = 100;
        timer.Tick += delegate { Refresh_(); };
        timer.Start();
        Shown += delegate
        {
            pin.Focus();
            string last = ip.Text.Trim();
            Thread t = new Thread(delegate() { Search(last); });
            t.IsBackground = true;
            t.Start();
        };
        FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (running && MessageBox.Show(this, "O envio ainda não terminou. Fechar mesmo assim?", Text, MessageBoxButtons.YesNo) != DialogResult.Yes)
                e.Cancel = true;
            else
            {
                closing = true;
                Sfx.PlayNow(Snd.Exit);
            }
        };
    }

    int S(float v) { return (int)Math.Round(v * scale); }

    // a dark title bar on Windows 10 and 11
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    void Input(TextBox box, float x, float y, float width, float size)
    {
        box.BorderStyle = BorderStyle.None;
        box.BackColor = Field_;
        box.ForeColor = White;
        box.Font = new Font("Segoe UI", size * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        box.SetBounds(S(x), S(y), S(width), S(size * 1.4f));
        Controls.Add(box);
    }

    void AcceptDrop(Control c)
    {
        c.AllowDrop = true;
        c.DragEnter += delegate(object s, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.Copy; dragOver = true; Invalidate(); }
        };
        c.DragLeave += delegate { dragOver = false; Invalidate(); };
        c.DragDrop += delegate(object s, DragEventArgs e)
        {
            dragOver = false;
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths != null) Pick(paths);
        };
    }

    static string Size_(long bytes)
    {
        return bytes >= 1L << 30 ? string.Format("{0:0.0} GB", bytes / 1073741824.0) : string.Format("{0:0.0} MB", bytes / 1048576.0);
    }

    public void Pick(string[] paths)
    {
        EndRename(true);
        if (history != null) { history = null; scroll = 0; }
        bool added = false;
        foreach (string path in paths)
            if (Directory.Exists(path) || File.Exists(path)) { queue.Add(path); added = true; }
        if (added) Sfx.Play(Snd.Add);
        if (!running) lock (gate) { result = null; text = ""; done = 0; }
        pin.Focus();
        Invalidate();
    }

    void Choose()
    {
        using (FolderBrowserDialog d = new FolderBrowserDialog())
        {
            d.Description = "Pasta do jogo (para vários de uma vez, arraste as pastas para a janela)";
            d.ShowNewFolderButton = false;
            if (d.ShowDialog(this) == DialogResult.OK) Pick(new string[] { d.SelectedPath });
        }
    }

    void EndRename(bool keep)
    {
        if (!editor.Visible) return;
        Job job = editing;
        editing = null;
        editor.Visible = false;
        if (keep && job != null) queue.Rename(job, editor.Text);
        Invalidate();
    }

    // looks for the Switch while nothing is being sent; never uses the code
    void Search(string last)
    {
        while (!closing)
        {
            if (!running)
            {
                string r = null;
                try { r = SwitchLink.Find(last); }
                catch (SocketException) { }
                if (r != null) last = r;
                lock (gate) found = r ?? "";
            }
            Thread.Sleep(2500);
        }
    }

    void Fail(string message)
    {
        lock (gate) result = "ERRO: " + message;
        Invalidate();
    }

    void Begin_()
    {
        if (running) return;
        EndRename(true);
        bool any;
        lock (queue.Jobs) any = queue.Jobs.Exists(delegate(Job j) { return j.State != JobState.Done; });
        if (!any) { Fail("Arraste a pasta do jogo primeiro."); return; }
        if (pin.Text.Length != 4) { Fail("Digite os 4 números do código que aparece no Switch."); pin.Focus(); return; }
        if (ip.Text.Trim().Length == 0) { Fail("Ainda não achei o Switch. Abra o LinkPC nele ou digite o IP."); return; }
        try { File.WriteAllText(Settings, ip.Text.Trim()); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        SwitchLink target = current = new SwitchLink(ip.Text, pin.Text);
        DateTime ticked = DateTime.MinValue;
        target.Arrived = delegate
        {
            if ((DateTime.Now - ticked).TotalSeconds < 0.3) return;
            ticked = DateTime.Now;
            Sfx.Play(Snd.Tick);
        };
        Sfx.Play(Snd.Start);
        lock (gate) { text = "Conferindo com o Switch..."; result = null; done = lastDone = 0; total = 1; }
        speed = 0;
        lastTime = DateTime.Now;
        running = true;
        ip.ReadOnly = true;
        Thread t = new Thread(delegate()
        {
            string r;
            try
            {
                r = queue.Run(target, delegate(string s, long d, long all) { lock (gate) { text = s; done = d; total = Math.Max(all, 1); } });
            }
            catch (Exception e) { r = "ERRO: " + e.Message; }
            lock (gate) result = r;
        });
        t.IsBackground = true;
        t.Start();
        Invalidate();
    }

    void Refresh_()
    {
        string finished = null;
        lock (gate)
        {
            if (running)
            {
                double seconds = (DateTime.Now - lastTime).TotalSeconds;
                if (current.Paused) { speed = 0; lastDone = done; lastTime = DateTime.Now; }
                else if (seconds >= 1)
                {
                    double now = Math.Max(0, done - lastDone) / seconds / 1048576.0;
                    speed = speed == 0 ? now : speed * 0.6 + now * 0.4;
                    lastDone = done;
                    lastTime = DateTime.Now;
                }
                if (result != null)
                {
                    running = false;
                    ip.ReadOnly = false;
                    finished = result;
                    if (result.StartsWith("Pronto")) found = ip.Text.Trim(); // it answered: never leave an old "not found" behind
                }
            }
            else if (found != null && found.Length > 0 && !typedIp && ip.Text != found) ip.Text = found;
        }
        if (finished != null && !current.Cancel) Sfx.Play(finished.StartsWith("Pronto") ? Snd.Done : Snd.Error);
        dash += 0.6;
        Invalidate();
    }

    // the job painted at this point, or null
    Job RowAt(Point p)
    {
        if (history != null || p.X < ListBox_.X || p.X > ListBox_.Right || p.Y < RowTop || p.Y >= RowTop + Rows * RowHeight) return null;
        int i = scroll + (p.Y - RowTop) / RowHeight;
        lock (queue.Jobs) return i < queue.Jobs.Count ? queue.Jobs[i] : null;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        EndRename(true);
        scroll -= Math.Sign(e.Delta);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        mouse = new Point((int)(e.X / scale), (int)(e.Y / scale));
        bool hand = DropBox.Contains(mouse) || HistoryButton.Contains(mouse) || !running && SendButton.Contains(mouse) || running && (CancelButton_.Contains(mouse) || PauseButton.Contains(mouse));
        Job job = RowAt(mouse);
        if (job != null && job.State != JobState.Sending) hand |= mouse.X >= 816 || mouse.X < 390 && job.State != JobState.Done && !job.IsFile;
        Cursor = hand ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        Point p = new Point((int)(e.X / scale), (int)(e.Y / scale));
        EndRename(true);
        Job job = RowAt(p);
        if (job != null)
        {
            if (p.X >= 816)
                lock (queue.Jobs) { if (job.State != JobState.Sending && queue.Jobs.Remove(job)) Sfx.Play(Snd.Remove); }
            else if (p.X < 390 && !job.IsFile && job.Ready && (job.State == JobState.Waiting || job.State == JobState.Failed))
            {
                editing = job;
                editor.Text = job.Name;
                editor.Top = S(RowTop + (p.Y - RowTop) / RowHeight * RowHeight + 8);
                editor.Visible = true;
                editor.Focus();
                editor.SelectAll();
            }
        }
        else if (HistoryButton.Contains(p))
        {
            history = history == null ? History.Read(queue.HistoryFile) : null;
            scroll = 0;
            Sfx.Play(history == null ? Snd.Remove : Snd.Add);
        }
        else if (IpBox.Contains(p)) ip.Focus();
        else if (p.X >= 470 && p.Y >= 414 && p.Y <= 494) pin.Focus();
        else if (DropBox.Contains(p)) Choose();
        else if (SendButton.Contains(p) && !running) Begin_();
        else if (PauseButton.Contains(p) && running)
        {
            current.Paused = !current.Paused;
            Sfx.Play(current.Paused ? Snd.Remove : Snd.Add);
        }
        else if (CancelButton_.Contains(p) && running) { current.Cancel = true; Sfx.Play(Snd.Stop); }
        Invalidate();
    }

    static GraphicsPath Round(RectangleF r, float radius)
    {
        GraphicsPath p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void Fill(Graphics g, RectangleF r, float radius, Color c)
    {
        using (GraphicsPath p = Round(r, radius))
        using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
    }

    static void Write(Graphics g, string s, float size, FontStyle style, Color c, RectangleF r, StringAlignment align)
    {
        using (Font f = new Font("Segoe UI", size, style, GraphicsUnit.Pixel))
        using (SolidBrush b = new SolidBrush(c))
        using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
        {
            sf.Alignment = align;
            sf.LineAlignment = StringAlignment.Center;
            sf.Trimming = StringTrimming.EllipsisPath;
            g.DrawString(s, f, b, r, sf);
        }
    }

    void PaintHistory(Graphics g)
    {
        scroll = Math.Max(0, Math.Min(scroll, history.Count - Rows));
        if (history.Count == 0) Write(g, "Nada foi enviado ainda", 22, FontStyle.Bold, Muted, new RectangleF(60, 268, 780, 34), StringAlignment.Center);
        for (int i = scroll; i < history.Count && i < scroll + Rows; i++)
        {
            string[] h = history[i];
            float y = RowTop + (i - scroll) * RowHeight;
            long bytes, seconds;
            long.TryParse(h[2], out bytes);
            long.TryParse(h[3], out seconds);
            bool ok = h[4] == "ok";
            Write(g, h[0], 14, FontStyle.Regular, Muted, new RectangleF(58, y + 5, 140, 30), StringAlignment.Near);
            Write(g, h[1], 17, FontStyle.Bold, White, new RectangleF(204, y + 5, 300, 30), StringAlignment.Near);
            Write(g, Size_(bytes) + "  ·  " + (seconds >= 60 ? seconds / 60 + " min " + seconds % 60 + " s" : seconds + " s"), 14, FontStyle.Regular, Muted, new RectangleF(512, y + 5, 180, 30), StringAlignment.Near);
            Write(g, ok ? "concluído" : h[4], 14, FontStyle.Bold, ok ? Green : Red, new RectangleF(696, y + 5, 150, 30), StringAlignment.Far);
        }
    }

    void PaintQueue(Graphics g, bool paused)
    {
        Fill(g, ListBox_, 18, Panel_);
        if (history != null) { PaintHistory(g); return; }
        lock (queue.Jobs)
        {
            scroll = Math.Max(0, Math.Min(scroll, queue.Jobs.Count - Rows));
            if (queue.Jobs.Count == 0)
            {
                Write(g, "A fila está vazia", 22, FontStyle.Bold, Muted, new RectangleF(60, 250, 780, 34), StringAlignment.Center);
                Write(g, "cada pasta vira um jogo em games/; clique no nome para mudar", 16, FontStyle.Regular, Muted, new RectangleF(60, 290, 780, 26), StringAlignment.Center);
            }
            for (int i = scroll; i < queue.Jobs.Count && i < scroll + Rows; i++)
            {
                Job j = queue.Jobs[i];
                float y = RowTop + (i - scroll) * RowHeight;
                RectangleF row = new RectangleF(48, y + 2, 804, RowHeight - 4);
                bool over = row.Contains(mouse);
                if (j.State == JobState.Sending || over) Fill(g, row, 10, Field_);
                Color c = j.State == JobState.Done ? Green : j.State == JobState.Failed ? Red : j.State == JobState.Sending ? (paused ? Orange : Cyan) : Muted;
                string status = !j.Ready ? "contando..." : j.State == JobState.Done ? "concluído" : j.State == JobState.Failed ? "falhou"
                    : j.State == JobState.Sending ? (paused ? "pausado  " : "enviando  ") + (int)(100.0 * j.Sent / j.Total) + "%" : "na fila";
                using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, 58, y + 15, 10, 10);
                Write(g, j.Name, 17, FontStyle.Bold, j.IsFile || j.State == JobState.Done ? White : Cyan, new RectangleF(76, y + 5, 312, 30), StringAlignment.Near);
                Write(g, j.Ready ? Size_(j.Bytes) + "  ·  " + j.Kind : "", 14, FontStyle.Regular, Muted, new RectangleF(396, y + 5, 262, 30), StringAlignment.Near);
                Write(g, status, 15, FontStyle.Bold, c, new RectangleF(660, y + 5, 150, 30), StringAlignment.Far);
                if (j.State != JobState.Sending) Write(g, "✕", 16, FontStyle.Bold, over && mouse.X >= 816 ? Red : Muted, new RectangleF(816, y + 5, 30, 30), StringAlignment.Center);
            }
            if (queue.Jobs.Count > Rows)
            {
                float h = (ListBox_.Height - 16) * Rows / queue.Jobs.Count;
                Fill(g, new RectangleF(854, 188 + (ListBox_.Height - 16 - h) * scroll / (queue.Jobs.Count - Rows), 4, h), 2, Muted);
            }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.ScaleTransform(scale, scale);
        string doing, outcome, search;
        long sent, all;
        lock (gate) { doing = text; outcome = result; search = found; sent = done; all = total; }
        bool paused = running && current.Paused;
        int count, ready = 0, number = 1;
        Job hovered = RowAt(mouse);
        lock (queue.Jobs)
        {
            count = queue.Jobs.Count;
            foreach (Job j in queue.Jobs)
            {
                if (j.State == JobState.Done || j.State == JobState.Failed) number++;
                if (j.State != JobState.Done) ready++;
            }
        }

        using (SolidBrush b = new SolidBrush(TopBar)) g.FillRectangle(b, 0, 0, 900, 62);
        Write(g, "DropLink", 30, FontStyle.Bold, Pink, new RectangleF(30, 8, 240, 46), StringAlignment.Near);
        float after;
        using (Font f = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel)) after = g.MeasureString("DropLink", f).Width;
        Write(g, "→ LinkPC NX2", 20, FontStyle.Regular, Cyan, new RectangleF(36 + after, 12, 300, 44), StringAlignment.Near);

        Fill(g, HistoryButton, 12, history != null ? Pink : HistoryButton.Contains(mouse) ? Color.FromArgb(78, 84, 112) : Field_);
        Write(g, history != null ? "Voltar à fila" : "Histórico", 17, FontStyle.Bold, White, HistoryButton, StringAlignment.Center);

        // drop area
        Fill(g, DropBox, 18, dragOver || DropBox.Contains(mouse) ? Color.FromArgb(38, 46, 70) : Panel_);
        using (GraphicsPath p = Round(DropBox, 18))
        using (Pen pen = new Pen(Cyan, 3))
        {
            pen.DashPattern = new float[] { 4, 3 };
            if (dragOver) pen.DashOffset = (float)(dash % 7);
            g.DrawPath(pen, p);
        }
        using (SolidBrush b = new SolidBrush(Cyan))
            g.FillPolygon(b, new PointF[] { new PointF(86, 94), new PointF(106, 94), new PointF(106, 118), new PointF(120, 118), new PointF(96, 146), new PointF(72, 118), new PointF(86, 118) });
        Write(g, "Arraste as pastas dos jogos aqui", 26, FontStyle.Bold, White, new RectangleF(140, 90, 700, 36), StringAlignment.Near);
        Write(g, "uma ou várias  ·  ou clique para escolher", 17, FontStyle.Regular, Muted, new RectangleF(142, 128, 700, 26), StringAlignment.Near);

        PaintQueue(g, paused);

        // address and code
        Write(g, "IP do Switch", 16, FontStyle.Regular, Muted, new RectangleF(36, 396, 300, 26), StringAlignment.Near);
        Fill(g, IpBox, 14, Field_);
        Write(g, "Código (4 dígitos)", 16, FontStyle.Regular, Muted, new RectangleF(466, 394, 300, 24), StringAlignment.Near);
        for (int i = 0; i < 4; i++)
        {
            RectangleF r = new RectangleF(470 + i * 100, 420, 90, 72);
            bool has = i < pin.Text.Length, next = pin.Focused && !running && i == Math.Min(pin.Text.Length, 3);
            Fill(g, r, 16, has ? Pink : Field_);
            if (next)
                using (GraphicsPath p = Round(r, 16))
                using (Pen pen = new Pen(has ? White : Pink, 3)) g.DrawPath(pen, p);
            if (has) Write(g, pin.Text.Substring(i, 1), 42, FontStyle.Bold, White, r, StringAlignment.Center);
        }

        // progress of the game being sent
        bool good = outcome != null && outcome.StartsWith("Pronto"), bad = outcome != null && !good;
        double part = good ? 1 : running || bad ? Math.Min(1.0, (double)sent / all) : 0;
        bool lost = running && !paused && doing.StartsWith("Reconectando"), checking = running && doing.StartsWith("Verificando");
        Color color = paused ? Orange : good || checking ? Green : lost ? Orange : bad ? Grey : Cyan;
        Fill(g, Bar, 20, Field_);
        string label = "";
        if (good) label = "100%  ·  concluído";
        else if (running)
        {
            int left = speed > 0.05 ? (int)((all - sent) / (speed * 1048576.0)) : -1;
            label = (int)(part * 100) + "%";
            if (paused) label += "  ·  pausado";
            else if (lost) label += "  ·  reconectando...";
            else if (checking) label += "  ·  conferindo o cartão";
            else if (left >= 0) label += string.Format("  ·  {0:0.0} MB/s  ·  faltam {1}", speed,
                left >= 3600 ? left / 3600 + " h " + left / 60 % 60 + " min" : left >= 60 ? left / 60 + " min " + left % 60 + " s" : left + " s");
        }
        RectangleF filled = new RectangleF(Bar.X, Bar.Y, (float)(Bar.Width * part), Bar.Height);
        if (part > 0)
        {
            using (GraphicsPath p = Round(Bar, 20))
            {
                GraphicsState saved = g.Save();
                g.SetClip(p);
                using (SolidBrush b = new SolidBrush(color)) g.FillRectangle(b, filled);
                g.Restore(saved);
            }
        }
        if (label.Length > 0)
        {
            Write(g, label, 18, FontStyle.Bold, White, Bar, StringAlignment.Center);
            GraphicsState saved = g.Save();
            g.SetClip(filled);
            Write(g, label, 18, FontStyle.Bold, Ink, Bar, StringAlignment.Center); // dark over the filled part
            g.Restore(saved);
        }

        // connection
        Color dot;
        string line, detail = "";
        if (running)
        {
            dot = paused || lost || doing.StartsWith("Conferindo") ? Orange : Green;
            line = paused ? "Pausado: Retomar continua do mesmo bloco"
                : lost ? "Reconectando: o envio continua sozinho"
                : doing.StartsWith("Conferindo") ? "Conferindo código, versão, nomes e espaço..."
                : "Conectado  ·  handshake OK  ·  " + (checking ? "conferindo o hash no cartão" : "hash por bloco OK");
            detail = (count > 1 ? "Jogo " + number + " de " + count + "  ·  " : "") + (doing.StartsWith("Conferindo") ? "" : doing);
        }
        else if (good) { dot = Green; line = "Concluído: tudo conferido no cartão"; detail = outcome; }
        else if (bad) { dot = Red; line = outcome; }
        else if (search == null) { dot = Orange; line = "Procurando o Switch..."; }
        else if (search.Length > 0) { dot = Green; line = "Switch encontrado em " + search; }
        else { dot = Red; line = "Switch não encontrado. O LinkPC está aberto?"; }
        if (hovered != null && hovered.State == JobState.Failed) detail = hovered.Message;
        using (SolidBrush b = new SolidBrush(dot)) g.FillEllipse(b, 42, 564, 16, 16);
        Write(g, line, 18, FontStyle.Regular, White, new RectangleF(68, 558, 800, 28), StringAlignment.Near);
        Write(g, detail, 15, FontStyle.Regular, Muted, new RectangleF(68, 588, 800, 24), StringAlignment.Near);

        // buttons
        Fill(g, CancelButton_, 16, running && CancelButton_.Contains(mouse) ? Color.FromArgb(78, 84, 112) : Grey);
        Write(g, "Cancelar", 22, FontStyle.Bold, running ? White : Muted, CancelButton_, StringAlignment.Center);
        Fill(g, PauseButton, 16, paused ? Orange : running && PauseButton.Contains(mouse) ? Color.FromArgb(78, 84, 112) : Grey);
        Write(g, paused ? "Retomar" : "Pausar", 22, FontStyle.Bold, paused ? Ink : running ? White : Muted, PauseButton, StringAlignment.Center);
        Fill(g, SendButton, 16, running ? Color.FromArgb(120, 48, 92) : SendButton.Contains(mouse) ? Color.FromArgb(255, 110, 190) : Pink);
        Write(g, running ? (paused ? "Pausado" : "Enviando...") : ready > 1 ? "Enviar " + ready + " jogos" : "Enviar", 24, FontStyle.Bold, running ? Muted : White, SendButton, StringAlignment.Center);
    }
}

static class Program
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--find")
        {
            string at = SwitchLink.Find(null);
            Console.WriteLine(at ?? "not found");
            return at == null ? 1 : 0;
        }
        if (args.Length >= 3)
        {
            string r;
            try { r = new SwitchLink(args[0], args[1]).Send(args[2], delegate { }); }
            catch (Exception e) { r = "ERRO: " + e.Message; }
            Console.WriteLine(r);
            if (args.Length > 3) File.WriteAllText(args[3], r);
            return r.StartsWith("Pronto") ? 0 : 1;
        }
        try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
        return 0;
    }
}
