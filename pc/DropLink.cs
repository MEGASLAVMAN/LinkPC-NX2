// DropLink - the PC side of LinkPC NX2: sends a game folder straight to the Switch 2 over the local network.
// Single exe: built with the C# compiler that ships with Windows (see build.bat).
// Window: run it.   Command line: DropLink.exe SWITCH_IP CODE FOLDER_OR_FILE [LOG_FILE]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("DropLink")]
[assembly: System.Reflection.AssemblyProduct("LinkPC NX2")]
[assembly: System.Reflection.AssemblyCompany("MEGASLAVMAN")]
[assembly: System.Reflection.AssemblyVersion("0.1.0.0")]

class LinkError : Exception { public LinkError(string m) : base(m) { } }

delegate void Report(string text, long done, long total);

class SwitchError : IOException { public SwitchError(string m) : base(m) { } } // the Switch answered with an error

class SwitchLink
{
    public const int Port = 8766;
    readonly string pin;
    string ip;
    public volatile bool Cancel;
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
        if (status == "401" || status == "403" || status == "426" || status == "507")
            throw new LinkError(char.ToUpper(body[0]) + body.Substring(1));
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
                    if (Cancel) throw new LinkError("Cancelado. Enviando de novo, continua de onde parou.");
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
    }

    // Runs one exchange with the Switch, trying again for as long as the network is down.
    // Only answers that are errors give up, after 8 in a row.
    void Retry(Action action, Report report, long done, long total, Func<long> moved)
    {
        int errors = 0, tries = 0;
        long last = -1;
        while (true)
        {
            if (Cancel) throw new LinkError("Cancelado. Enviando de novo, continua de onde parou.");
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

    static List<Item> List(string source)
    {
        source = System.IO.Path.GetFullPath(source).TrimEnd('\\', '/');
        List<Item> items = new List<Item>();
        if (File.Exists(source))
        {
            items.Add(new Item { Path = source, Rel = System.IO.Path.GetFileName(source), Size = new FileInfo(source).Length });
            return items;
        }
        string top = System.IO.Path.GetFileName(source);
        if (top.Length == 0 || top.EndsWith(":")) top = "jogo";
        string[] files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
            items.Add(new Item { Path = file, Rel = top + "/" + file.Substring(source.Length + 1).Replace('\\', '/'), Size = new FileInfo(file).Length });
        return items;
    }

    public string Send(string source, Report report)
    {
        List<Item> files = List(source);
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
            Retry(delegate { Call("GET", "/done", null, 0, ""); }, report, done, total, delegate { return 0; });
            return string.Format("Pronto: {0} arquivos, {1:0.0} MB em {2:0} s, conferidos por SHA-256{3}", files.Count, total / 1048576.0,
                clock.Elapsed.TotalSeconds, bad > 0 ? " (" + bad + " blocos reenviados)" : "");
        }
        finally { Close(); KeepPcAwake(false); }
    }
}

class MainForm : Form
{
    static readonly string Settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DropLink.txt");
    static readonly Color Back = Color.FromArgb(24, 27, 37), TopBar = Color.FromArgb(15, 17, 25), Panel_ = Color.FromArgb(31, 36, 53),
        Field_ = Color.FromArgb(40, 44, 63), Cyan = Color.FromArgb(0, 221, 255), Pink = Color.FromArgb(255, 70, 170),
        Green = Color.FromArgb(34, 204, 122), Orange = Color.FromArgb(255, 170, 48), Red = Color.FromArgb(255, 84, 96),
        Grey = Color.FromArgb(52, 56, 76), Muted = Color.FromArgb(160, 166, 195), White = Color.White, Ink = Color.FromArgb(14, 18, 34);
    static readonly RectangleF DropBox = new RectangleF(40, 82, 820, 196), IpBox = new RectangleF(40, 330, 390, 58),
        Bar = new RectangleF(40, 410, 820, 44), CancelButton_ = new RectangleF(40, 536, 220, 58), SendButton = new RectangleF(560, 536, 300, 58);

    readonly TextBox ip = new TextBox(), pin = new TextBox();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly object gate = new object();
    readonly float scale = 1;
    string source = "", sourceName = "", sourceInfo = "", text = "", result, found;
    long done, total = 1, lastDone;
    DateTime lastTime = DateTime.Now;
    double speed, dash;
    volatile bool running, closing;
    bool typedIp, dragOver;
    Point mouse;
    SwitchLink current;

    public MainForm()
    {
        Text = "DropLink - LinkPC NX2";
        using (Stream art = typeof(MainForm).Assembly.GetManifestResourceStream("DropLink.ico"))
            if (art != null) Icon = new Icon(art); // all sizes: title bar and taskbar
        using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        scale = Math.Min(scale, Math.Min(area.Width / 930f, area.Height / 670f));
        BackColor = Back;
        DoubleBuffered = true;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(S(900), S(620));
        KeyPreview = true;

        Input(ip, 58, 344, 354, 22);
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

        AllowDrop = true;
        AcceptDrop(this);
        AcceptDrop(ip);
        KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; if (!running) Begin_(); } };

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
            else closing = true;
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
            if (!running && e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.Copy; dragOver = true; Invalidate(); }
        };
        c.DragLeave += delegate { dragOver = false; Invalidate(); };
        c.DragDrop += delegate(object s, DragEventArgs e)
        {
            dragOver = false;
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (!running && paths != null && paths.Length > 0) Pick(paths[0]);
        };
    }

    static string Size_(long bytes)
    {
        return bytes >= 1L << 30 ? string.Format("{0:0.0} GB", bytes / 1073741824.0) : string.Format("{0:0.0} MB", bytes / 1048576.0);
    }

    void Pick(string path)
    {
        source = path;
        sourceName = Path.GetFileName(path.TrimEnd('\\', '/'));
        if (sourceName.Length == 0) sourceName = path;
        sourceInfo = "contando os arquivos...";
        lock (gate) { result = null; text = ""; done = 0; }
        Thread t = new Thread(delegate()
        {
            string info;
            try
            {
                long bytes = 0;
                int count = 0;
                if (File.Exists(path)) { bytes = new FileInfo(path).Length; count = 1; }
                else foreach (string f in Directory.GetFiles(path, "*", SearchOption.AllDirectories)) { bytes += new FileInfo(f).Length; count++; }
                info = Size_(bytes) + "  ·  " + count + (count == 1 ? " arquivo" : " arquivos");
            }
            catch (Exception e) { info = e.Message; }
            lock (gate) if (source == path) sourceInfo = info;
        });
        t.IsBackground = true;
        t.Start();
        pin.Focus();
        Invalidate();
    }

    void Choose()
    {
        using (FolderBrowserDialog d = new FolderBrowserDialog())
        {
            d.Description = "Pasta do jogo";
            d.ShowNewFolderButton = false;
            if (d.ShowDialog(this) == DialogResult.OK) Pick(d.SelectedPath);
        }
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
        if (!(Directory.Exists(source) || File.Exists(source))) { Fail("Arraste a pasta do jogo primeiro."); return; }
        if (pin.Text.Length != 4) { Fail("Digite os 4 números do código que aparece no Switch."); pin.Focus(); return; }
        if (ip.Text.Trim().Length == 0) { Fail("Ainda não achei o Switch. Abra o LinkPC nele ou digite o IP."); return; }
        try { File.WriteAllText(Settings, ip.Text.Trim()); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        SwitchLink target = current = new SwitchLink(ip.Text, pin.Text);
        string from = source;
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
                r = target.Send(from, delegate(string s, long d, long all) { lock (gate) { text = s; done = d; total = Math.Max(all, 1); } });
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
        lock (gate)
        {
            if (running)
            {
                double seconds = (DateTime.Now - lastTime).TotalSeconds;
                if (seconds >= 1)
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
                    if (result.StartsWith("Pronto")) found = ip.Text.Trim(); // it answered: never leave an old "not found" behind
                }
            }
            else if (found != null && found.Length > 0 && !typedIp && ip.Text != found) ip.Text = found;
        }
        dash += 0.6;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        mouse = new Point((int)(e.X / scale), (int)(e.Y / scale));
        bool hand = !running && (DropBox.Contains(mouse) || SendButton.Contains(mouse)) || running && CancelButton_.Contains(mouse);
        Cursor = hand ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        Point p = new Point((int)(e.X / scale), (int)(e.Y / scale));
        if (IpBox.Contains(p)) ip.Focus();
        else if (p.X >= 470 && p.Y >= 318 && p.Y <= 394) pin.Focus();
        else if (DropBox.Contains(p) && !running) Choose();
        else if (SendButton.Contains(p) && !running) Begin_();
        else if (CancelButton_.Contains(p) && running && current != null) current.Cancel = true;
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

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.ScaleTransform(scale, scale);
        string doing, outcome, search, info;
        long sent, all;
        lock (gate) { doing = text; outcome = result; search = found; sent = done; all = total; info = sourceInfo; }

        using (SolidBrush b = new SolidBrush(TopBar)) g.FillRectangle(b, 0, 0, 900, 62);
        Write(g, "DropLink", 30, FontStyle.Bold, Pink, new RectangleF(30, 8, 240, 46), StringAlignment.Near);
        float after;
        using (Font f = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel)) after = g.MeasureString("DropLink", f).Width;
        Write(g, "→ LinkPC NX2", 20, FontStyle.Regular, Cyan, new RectangleF(36 + after, 12, 300, 44), StringAlignment.Near);

        // drop area
        Fill(g, DropBox, 22, dragOver || !running && DropBox.Contains(mouse) ? Color.FromArgb(38, 46, 70) : Panel_);
        using (GraphicsPath p = Round(DropBox, 22))
        using (Pen pen = new Pen(Cyan, 3))
        {
            pen.DashPattern = new float[] { 4, 3 };
            if (dragOver) pen.DashOffset = (float)(dash % 7);
            g.DrawPath(pen, p);
        }
        using (SolidBrush b = new SolidBrush(Cyan))
            g.FillPolygon(b, new PointF[] { new PointF(438, 102), new PointF(462, 102), new PointF(462, 130), new PointF(478, 130), new PointF(450, 160), new PointF(422, 130), new PointF(438, 130) });
        bool picked = source.Length > 0;
        Write(g, picked ? sourceName : "Arraste a pasta do jogo aqui", 28, FontStyle.Bold, White, new RectangleF(60, 170, 780, 42), StringAlignment.Center);
        Write(g, picked ? source : "ou clique para escolher", 17, FontStyle.Regular, Muted, new RectangleF(60, 212, 780, 26), StringAlignment.Center);
        if (picked) Write(g, info, 18, FontStyle.Bold, Cyan, new RectangleF(60, 240, 780, 28), StringAlignment.Center);

        // address and code
        Write(g, "IP do Switch", 16, FontStyle.Regular, Muted, new RectangleF(36, 294, 300, 28), StringAlignment.Near);
        Fill(g, IpBox, 14, Field_);
        Write(g, "Código (4 dígitos)", 16, FontStyle.Regular, Muted, new RectangleF(466, 294, 300, 28), StringAlignment.Near);
        for (int i = 0; i < 4; i++)
        {
            RectangleF r = new RectangleF(470 + i * 100, 322, 90, 74);
            bool has = i < pin.Text.Length, next = pin.Focused && !running && i == Math.Min(pin.Text.Length, 3);
            Fill(g, r, 16, has ? Pink : Field_);
            if (next)
                using (GraphicsPath p = Round(r, 16))
                using (Pen pen = new Pen(has ? White : Pink, 3)) g.DrawPath(pen, p);
            if (has) Write(g, pin.Text.Substring(i, 1), 42, FontStyle.Bold, White, r, StringAlignment.Center);
        }

        // progress
        bool good = outcome != null && outcome.StartsWith("Pronto"), bad = outcome != null && !good;
        double part = good ? 1 : running || bad ? Math.Min(1.0, (double)sent / all) : 0;
        bool lost = running && doing.StartsWith("Reconectando"), checking = running && doing.StartsWith("Verificando");
        Color color = good || checking ? Green : lost ? Orange : bad ? Grey : Cyan;
        Fill(g, Bar, 22, Field_);
        string label = "";
        if (good) label = "100%  ·  concluído";
        else if (running)
        {
            int left = speed > 0.05 ? (int)((all - sent) / (speed * 1048576.0)) : -1;
            label = (int)(part * 100) + "%";
            if (lost) label += "  ·  reconectando...";
            else if (checking) label += "  ·  conferindo o cartão";
            else if (left >= 0) label += string.Format("  ·  {0:0.0} MB/s  ·  faltam {1}", speed,
                left >= 3600 ? left / 3600 + " h " + left / 60 % 60 + " min" : left >= 60 ? left / 60 + " min " + left % 60 + " s" : left + " s");
        }
        RectangleF filled = new RectangleF(Bar.X, Bar.Y, (float)(Bar.Width * part), Bar.Height);
        if (part > 0)
        {
            using (GraphicsPath p = Round(Bar, 22))
            {
                GraphicsState saved = g.Save();
                g.SetClip(p);
                using (SolidBrush b = new SolidBrush(color)) g.FillRectangle(b, filled);
                g.Restore(saved);
            }
        }
        if (label.Length > 0)
        {
            Write(g, label, 19, FontStyle.Bold, White, Bar, StringAlignment.Center);
            GraphicsState saved = g.Save();
            g.SetClip(filled);
            Write(g, label, 19, FontStyle.Bold, Ink, Bar, StringAlignment.Center); // dark over the filled part
            g.Restore(saved);
        }

        // connection
        Color dot;
        string line, detail = "";
        if (running)
        {
            dot = lost ? Orange : doing.StartsWith("Conferindo") ? Orange : Green;
            line = lost ? "Reconectando: o envio continua sozinho"
                : doing.StartsWith("Conferindo") ? "Conferindo código, versão, nomes e espaço..."
                : "Conectado  ·  handshake OK  ·  " + (checking ? "conferindo o hash no cartão" : "hash por bloco OK");
            detail = doing.StartsWith("Conferindo") ? "" : doing;
        }
        else if (good) { dot = Green; line = "Concluído: tudo conferido no cartão"; detail = outcome; }
        else if (bad) { dot = Red; line = outcome; }
        else if (search == null) { dot = Orange; line = "Procurando o Switch..."; }
        else if (search.Length > 0) { dot = Green; line = "Switch encontrado em " + search; }
        else { dot = Red; line = "Switch não encontrado. O LinkPC está aberto?"; }
        using (SolidBrush b = new SolidBrush(dot)) g.FillEllipse(b, 42, 474, 18, 18);
        Write(g, line, 19, FontStyle.Regular, White, new RectangleF(68, 468, 800, 30), StringAlignment.Near);
        Write(g, detail, 15, FontStyle.Regular, Muted, new RectangleF(68, 498, 800, 26), StringAlignment.Near);

        // buttons
        Fill(g, CancelButton_, 16, running && CancelButton_.Contains(mouse) ? Color.FromArgb(78, 84, 112) : Grey);
        Write(g, "Cancelar", 22, FontStyle.Bold, running ? White : Muted, CancelButton_, StringAlignment.Center);
        Fill(g, SendButton, 16, running ? Color.FromArgb(120, 48, 92) : SendButton.Contains(mouse) ? Color.FromArgb(255, 110, 190) : Pink);
        Write(g, running ? "Enviando..." : "Enviar", 24, FontStyle.Bold, running ? Muted : White, SendButton, StringAlignment.Center);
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
