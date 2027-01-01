/* LinkPC NX2 - FTP server: one thread waits for connections, one thread per client (at most 4).
 * The password is the code shown on the screen. */
#include <arpa/inet.h>
#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <poll.h>
#include <pthread.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#ifdef __SWITCH__
#include <switch.h>
#endif
#include "ftp.h"

#ifndef MSG_NOSIGNAL
#define MSG_NOSIGNAL 0
#endif

#define CLIENTS 4
#define PATH_CAP 1024
#define DATA_BLOCK (256 << 10)
#define IDLE_LIMIT_MS (10 * 60 * 1000)
#define DATA_LIMIT_MS 30000

typedef struct {
    pthread_t thread;
    int used, finished;
    int ctl, pasv;
    int logged, user_ok;
    long long rest;
    char cwd[PATH_CAP], from[PATH_CAP];
    char in[2048];
    size_t have;
} session;

static session clients[CLIENTS];
static pthread_t acceptor;
static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
static ftp_status status;
static volatile int stopping;
static int listener = -1;
static int wrong;
static int next_port;
static char base[256], secret[32];

static void note(const char *fmt, ...)
{
    char line[sizeof status.log[0]];
    va_list ap;

    va_start(ap, fmt);
    vsnprintf(line, sizeof line, fmt, ap);
    va_end(ap);
    pthread_mutex_lock(&lock);
    memmove(status.log[0], status.log[1], sizeof status.log[0] * (FTP_LINES - 1));
    memcpy(status.log[FTP_LINES - 1], line, sizeof line);
    pthread_mutex_unlock(&lock);
}

static void did(int *counter)
{
    pthread_mutex_lock(&lock);
    (*counter)++;
    pthread_mutex_unlock(&lock);
}

static void moved(size_t n)
{
    pthread_mutex_lock(&lock);
    status.bytes += (long long)n;
    pthread_mutex_unlock(&lock);
}

/* 1 when ready, 0 on timeout or when the server is being turned off */
static int wait_for(int fd, short events, int limit_ms)
{
    int waited = 0;

    while (!stopping && waited < limit_ms)
    {
        struct pollfd p = { fd, events, 0 };
        int r = poll(&p, 1, 100);
        if (r > 0) return 1;
        if (r < 0 && errno != EINTR) return 0;
        waited += 100;
    }
    return 0;
}

static int send_all(int fd, const char *p, size_t n)
{
    while (n)
    {
        ssize_t w;
        if (!wait_for(fd, POLLOUT, DATA_LIMIT_MS)) return 0;
        w = send(fd, p, n, MSG_NOSIGNAL);
        if (w <= 0) return 0;
        p += w;
        n -= (size_t)w;
    }
    return 1;
}

static void say(session *s, const char *fmt, ...)
{
    char line[PATH_CAP + 64];
    va_list ap;
    int n;

    va_start(ap, fmt);
    n = vsnprintf(line, sizeof line - 2, fmt, ap);
    va_end(ap);
    if (n > (int)sizeof line - 3) n = (int)sizeof line - 3;
    memcpy(line + n, "\r\n", 2);
    send_all(s->ctl, line, (size_t)n + 2);
}

/* joins the current folder and the argument, resolving "." and ".."; never goes above "/" */
static int resolve(const session *s, const char *arg, char *out)
{
    char whole[PATH_CAP * 2], *part, *save = NULL;
    size_t n = 0;

    if (arg[0] == '/') snprintf(whole, sizeof whole, "%s", arg);
    else snprintf(whole, sizeof whole, "%s/%s", s->cwd, arg);
    out[0] = 0;
    for (part = strtok_r(whole, "/", &save); part; part = strtok_r(NULL, "/", &save))
    {
        size_t len = strlen(part);
        if (!strcmp(part, ".")) continue;
        if (!strcmp(part, ".."))
        {
            char *slash = strrchr(out, '/');
            if (slash) *slash = 0;
            n = strlen(out);
            continue;
        }
        if (strchr(part, '\\') || strchr(part, ':') || n + len + 2 > PATH_CAP - 300) return 0;
        out[n++] = '/';
        memcpy(out + n, part, len + 1);
        n += len;
    }
    if (!n) strcpy(out, "/");
    return 1;
}

static void real_path(const char *virtual_path, char *out, size_t cap)
{
    snprintf(out, cap, "%s%s", base, virtual_path);
}

static void close_passive(session *s)
{
    if (s->pasv >= 0) close(s->pasv);
    s->pasv = -1;
}

static void passive(session *s, int extended)
{
    struct sockaddr_in addr;
    socklen_t len = sizeof addr;
    int i, one = 1, port = 0;
    unsigned char *ip;

    close_passive(s);
    for (i = 0; i < 100 && s->pasv < 0; i++)
    {
        struct sockaddr_in a;
        int fd = socket(AF_INET, SOCK_STREAM, 0);

        if (fd < 0) break;
        pthread_mutex_lock(&lock);
        port = 50000 + next_port++ % 200;
        pthread_mutex_unlock(&lock);
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
        memset(&a, 0, sizeof a);
        a.sin_family = AF_INET;
        a.sin_addr.s_addr = htonl(INADDR_ANY);
        a.sin_port = htons((unsigned short)port);
        if (bind(fd, (struct sockaddr *)&a, sizeof a) || listen(fd, 1)) close(fd);
        else s->pasv = fd;
    }
    if (s->pasv < 0 || getsockname(s->ctl, (struct sockaddr *)&addr, &len)) { close_passive(s); say(s, "425 sem porta de dados"); return; }
    if (extended) { say(s, "229 Entering Extended Passive Mode (|||%d|)", port); return; }
    ip = (unsigned char *)&addr.sin_addr;
    say(s, "227 Entering Passive Mode (%d,%d,%d,%d,%d,%d)", ip[0], ip[1], ip[2], ip[3], port >> 8, port & 255);
}

/* the data connection, only from the same computer as the commands */
static int open_data(session *s)
{
    struct sockaddr_in data, ctl;
    socklen_t a = sizeof data, b = sizeof ctl;
    int fd = -1;

    if (s->pasv < 0) { say(s, "425 use PASV antes"); return -1; }
    say(s, "150 ok");
    if (wait_for(s->pasv, POLLIN, DATA_LIMIT_MS)) fd = accept(s->pasv, (struct sockaddr *)&data, &a);
    close_passive(s);
    if (fd >= 0 && (getpeername(s->ctl, (struct sockaddr *)&ctl, &b) || ctl.sin_addr.s_addr != data.sin_addr.s_addr))
    {
        close(fd);
        fd = -1;
    }
    if (fd < 0) say(s, "425 a conexão de dados não abriu");
    return fd;
}

/* newest file directly inside a folder; looks at no more than 256 entries */
static time_t newest_inside(const char *path, int depth)
{
    char full[PATH_CAP + 900];
    struct dirent *e;
    struct stat st;
    time_t newest = 0;
    int seen = 0;
    DIR *d = opendir(path);

    if (!d) return 0;
    while (seen < 256 && (e = readdir(d)))
    {
        time_t t = 0;
        if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..")) continue;
        seen++;
        snprintf(full, sizeof full, "%s/%s", path, e->d_name);
        if (stat(full, &st)) continue;
        if (!S_ISDIR(st.st_mode)) t = st.st_mtime;
        else if (depth > 0) t = newest_inside(full, depth - 1);
        if (t > newest) newest = t;
    }
    closedir(d);
    return newest;
}

/* stat() on the Switch gives no date for folders: ask the system, and if it has none, use the newest file inside */
static void folder_time(const char *path, struct stat *st)
{
    if (!S_ISDIR(st->st_mode) || st->st_mtime > 0) return;
#ifdef __SWITCH__
    {
        static const char device[] = "sdmc:";
        FsFileSystem *fs = fsdevGetDeviceFileSystem("sdmc");
        FsTimeStampRaw ts;
        if (fs && !strncmp(path, device, sizeof device - 1) && R_SUCCEEDED(fsFsGetFileTimeStampRaw(fs, path + sizeof device - 1, &ts)) && ts.is_valid)
        {
            st->st_mtime = (time_t)ts.modified;
            return;
        }
    }
#endif
    st->st_mtime = newest_inside(path, 2);
}

static void list_line(char *out, size_t cap, const char *name, const struct stat *st, int kind)
{
    static const char months[] = "JanFebMarAprMayJunJulAugSepOctNovDec";
    struct tm tm;
    time_t when = st->st_mtime;
    int dir = S_ISDIR(st->st_mode);

    memset(&tm, 0, sizeof tm);
    gmtime_r(&when, &tm);
    if (kind == 'N') snprintf(out, cap, "%s\r\n", name);
    else if (kind == 'M')
        snprintf(out, cap, "type=%s;size=%lld;modify=%04d%02d%02d%02d%02d%02d; %s\r\n", dir ? "dir" : "file", (long long)st->st_size,
                 tm.tm_year + 1900, tm.tm_mon + 1, tm.tm_mday, tm.tm_hour, tm.tm_min, tm.tm_sec, name);
    else
        snprintf(out, cap, "%crw-rw-rw- 1 switch switch %lld %.3s %2d %5d %s\r\n", dir ? 'd' : '-', (long long)st->st_size,
                 months + 3 * (tm.tm_mon % 12), tm.tm_mday, tm.tm_year + 1900, name);
}

static void list(session *s, const char *arg, int kind)
{
    char v[PATH_CAP], path[PATH_CAP + 256], full[PATH_CAP + 600], line[800];
    struct stat st;
    struct dirent *e;
    DIR *d;
    int fd, ok = 1;

    if (kind != 'M') while (arg[0] == '-') { arg += strcspn(arg, " "); while (*arg == ' ') arg++; }
    if (!resolve(s, arg, v)) { say(s, "550 caminho inválido"); return; }
    real_path(v, path, sizeof path);
    d = opendir(path);
    if (!d) { say(s, "550 pasta não encontrada"); return; }
    fd = open_data(s);
    if (fd < 0) { closedir(d); return; }
    while (ok && (e = readdir(d)))
    {
        if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..")) continue;
        snprintf(full, sizeof full, "%s%s%s", path, path[strlen(path) - 1] == '/' ? "" : "/", e->d_name);
        if (stat(full, &st)) memset(&st, 0, sizeof st);
        else folder_time(full, &st);
        list_line(line, sizeof line, e->d_name, &st, kind);
        ok = send_all(fd, line, strlen(line));
    }
    closedir(d);
    close(fd);
    say(s, ok ? "226 fim" : "426 interrompido");
}

static void retrieve(session *s, const char *v, const char *path, long long rest)
{
    char *buf = malloc(DATA_BLOCK);
    int in = open(path, O_RDONLY), fd, ok = 1;

    if (!buf || in < 0 || (rest && lseek(in, (off_t)rest, SEEK_SET) < 0)) say(s, "550 não consegui ler o arquivo");
    else if ((fd = open_data(s)) >= 0)
    {
        note("Enviando %s", v);
        for (;;)
        {
            ssize_t n = read(in, buf, DATA_BLOCK);
            if (n < 0) ok = 0;
            if (n <= 0) break;
            if (!send_all(fd, buf, (size_t)n)) { ok = 0; break; }
            moved((size_t)n);
        }
        close(fd);
        note("%s %s", ok ? "Enviado:" : "Envio interrompido:", v);
        say(s, ok ? "226 fim" : "426 interrompido");
    }
    if (in >= 0) close(in);
    free(buf);
}

static void store(session *s, const char *v, const char *path, long long rest, int append)
{
    char *buf = malloc(DATA_BLOCK);
    int out = open(path, O_WRONLY | O_CREAT | (rest || append ? 0 : O_TRUNC), 0666), fd, ok = 1, full = 0;
    size_t have = 0;

    if (!buf || out < 0 || (append ? lseek(out, 0, SEEK_END) : lseek(out, (off_t)rest, SEEK_SET)) < 0)
        say(s, "550 não consegui gravar o arquivo");
    else if ((fd = open_data(s)) >= 0)
    {
        note("Recebendo %s", v);
        for (;;)
        {
            ssize_t n = -1;
            if (wait_for(fd, POLLIN, DATA_LIMIT_MS)) n = recv(fd, buf + have, DATA_BLOCK - have, 0);
            if (n < 0) ok = 0;
            if (n > 0) have += (size_t)n;
            /* writes to the card in large pieces */
            if (have == DATA_BLOCK || (n <= 0 && have))
            {
                if (write(out, buf, have) != (ssize_t)have) { ok = 0; full = 1; break; }
                moved(have);
                have = 0;
            }
            if (n <= 0) break;
        }
        close(fd);
        if (close(out)) { ok = 0; full = 1; }
        out = -1;
        note("%s %s", ok ? "Recebido:" : "Falhou:", v);
        if (ok) did(&status.received);
        say(s, ok ? "226 gravado" : full ? "452 erro ao gravar no cartão" : "426 interrompido");
    }
    if (out >= 0) close(out);
    free(buf);
}

/* returns 0 to end the session */
static int command(session *s, char *line)
{
    char *arg = strchr(line, ' '), v[PATH_CAP], path[PATH_CAP + 256];
    struct stat st;
    long long rest = s->rest;

    if (arg) *arg++ = 0;
    else arg = line + strlen(line);

    if (!strcasecmp(line, "QUIT")) { say(s, "221 tchau"); return 0; }
    if (!strcasecmp(line, "USER")) { s->logged = 0; s->user_ok = 1; say(s, "331 a senha é o código da tela"); return 1; }
    if (!strcasecmp(line, "PASS"))
    {
        int good, locked;
        pthread_mutex_lock(&lock);
        good = s->user_ok && wrong < 5 && !strcmp(arg, secret);
        if (good) wrong = 0;
        else wrong++;
        locked = status.locked = wrong >= 5;
        pthread_mutex_unlock(&lock);
        if (good) { s->logged = 1; say(s, "230 ok"); note("Computador conectado"); return 1; }
        note(locked ? "Bloqueado: desligue e ligue o FTP" : "Senha errada");
        usleep(500000);
        say(s, "530 senha errada");
        return 0;
    }
    if (!strcasecmp(line, "FEAT")) { say(s, "211-Features:\r\n PASV\r\n EPSV\r\n SIZE\r\n MDTM\r\n MLSD\r\n REST STREAM\r\n UTF8\r\n211 End"); return 1; }
    if (!strcasecmp(line, "SYST")) { say(s, "215 UNIX Type: L8"); return 1; }
    if (!strcasecmp(line, "OPTS") || !strcasecmp(line, "NOOP")) { say(s, "200 ok"); return 1; }
    if (!s->logged) { say(s, "530 faça o login"); return 1; }
    s->rest = 0;

    if (!strcasecmp(line, "TYPE") || !strcasecmp(line, "MODE") || !strcasecmp(line, "STRU")) say(s, "200 ok");
    else if (!strcasecmp(line, "PWD") || !strcasecmp(line, "XPWD")) say(s, "257 \"%s\"", s->cwd);
    else if (!strcasecmp(line, "PASV")) { passive(s, 0); s->rest = rest; }
    else if (!strcasecmp(line, "EPSV")) { passive(s, 1); s->rest = rest; }
    else if (!strcasecmp(line, "REST")) { s->rest = strtoll(arg, NULL, 10); if (s->rest < 0) s->rest = 0; say(s, "350 ok"); }
    else if (!strcasecmp(line, "LIST")) list(s, arg, 'L');
    else if (!strcasecmp(line, "NLST")) list(s, arg, 'N');
    else if (!strcasecmp(line, "MLSD")) list(s, arg, 'M');
    else if (!strcasecmp(line, "ABOR")) { close_passive(s); say(s, "226 ok"); }
    else
    {
        const char *name = !strcasecmp(line, "CDUP") ? ".." : arg;
        if (!*name) { say(s, "502 comando não suportado"); return 1; }
        if (!resolve(s, name, v)) { say(s, "550 caminho inválido"); return 1; }
        real_path(v, path, sizeof path);
        if (!strcasecmp(line, "CWD") || !strcasecmp(line, "CDUP"))
        {
            DIR *d = opendir(path);
            if (!d) say(s, "550 pasta não encontrada");
            else { closedir(d); strcpy(s->cwd, v); say(s, "250 ok"); }
        }
        else if (!strcasecmp(line, "SIZE"))
        {
            if (stat(path, &st) || S_ISDIR(st.st_mode)) say(s, "550 não existe");
            else say(s, "213 %lld", (long long)st.st_size);
        }
        else if (!strcasecmp(line, "MDTM"))
        {
            struct tm tm;
            if (stat(path, &st)) say(s, "550 não existe");
            else
            {
                folder_time(path, &st);
                time_t when = st.st_mtime;
                memset(&tm, 0, sizeof tm);
                gmtime_r(&when, &tm);
                say(s, "213 %04d%02d%02d%02d%02d%02d", tm.tm_year + 1900, tm.tm_mon + 1, tm.tm_mday, tm.tm_hour, tm.tm_min, tm.tm_sec);
            }
        }
        else if (!strcasecmp(line, "RETR")) retrieve(s, v, path, rest);
        else if (!strcasecmp(line, "STOR")) store(s, v, path, rest, 0);
        else if (!strcasecmp(line, "APPE")) store(s, v, path, 0, 1);
        else if (!strcmp(v, "/")) say(s, "550 não permitido");
        else if (!strcasecmp(line, "DELE"))
        {
            if (unlink(path)) say(s, "550 não consegui apagar");
            else { note("Apagado: %s", v); did(&status.deleted); say(s, "250 apagado"); }
        }
        else if (!strcasecmp(line, "MKD") || !strcasecmp(line, "XMKD"))
        {
            if (mkdir(path, 0777)) say(s, "550 não consegui criar");
            else { note("Pasta criada: %s", v); say(s, "257 \"%s\"", v); }
        }
        else if (!strcasecmp(line, "RMD") || !strcasecmp(line, "XRMD"))
        {
            if (rmdir(path)) say(s, "550 a pasta não está vazia");
            else { note("Pasta apagada: %s", v); did(&status.deleted); say(s, "250 apagada"); }
        }
        else if (!strcasecmp(line, "RNFR"))
        {
            if (stat(path, &st)) say(s, "550 não existe");
            else { strcpy(s->from, path); say(s, "350 ok"); }
        }
        else if (!strcasecmp(line, "RNTO"))
        {
            if (!s->from[0] || rename(s->from, path)) say(s, "550 não consegui renomear");
            else { note("Renomeado para %s", v); did(&status.renamed); say(s, "250 ok"); }
            s->from[0] = 0;
        }
        else say(s, "502 comando não suportado");
    }
    return 1;
}

static void *serve(void *arg)
{
    session *s = arg;

    say(s, "220 LinkPC NX2");
    for (;;)
    {
        char *end = memchr(s->in, '\n', s->have), line[sizeof s->in];
        size_t n;

        if (!end)
        {
            ssize_t r;
            if (s->have >= sizeof s->in || !wait_for(s->ctl, POLLIN, IDLE_LIMIT_MS)) break;
            r = recv(s->ctl, s->in + s->have, sizeof s->in - s->have, 0);
            if (r <= 0) break;
            s->have += (size_t)r;
            continue;
        }
        n = (size_t)(end - s->in);
        memcpy(line, s->in, n);
        line[n] = 0;
        if (n && line[n - 1] == '\r') line[n - 1] = 0;
        s->have -= n + 1;
        memmove(s->in, end + 1, s->have);
        if (!command(s, line)) break;
    }
    close_passive(s);
    close(s->ctl);
    pthread_mutex_lock(&lock);
    status.clients--;
    s->finished = 1;
    pthread_mutex_unlock(&lock);
    return NULL;
}

static int start_thread(pthread_t *t, void *(*run)(void *), void *arg)
{
    pthread_attr_t attr;
    int r;

    pthread_attr_init(&attr);
    pthread_attr_setstacksize(&attr, 0x20000);
    r = pthread_create(t, &attr, run, arg);
    pthread_attr_destroy(&attr);
    return !r;
}

static void *wait_clients(void *unused)
{
    (void)unused;
    while (!stopping)
    {
        session *s = NULL;
        int i, c;

        if (!wait_for(listener, POLLIN, 1000)) continue;
        c = accept(listener, NULL, NULL);
        if (c < 0) { usleep(200000); continue; }
        for (i = 0; i < CLIENTS && !s; i++)
        {
            int done;
            pthread_mutex_lock(&lock);
            done = clients[i].used && clients[i].finished;
            pthread_mutex_unlock(&lock);
            if (done) { pthread_join(clients[i].thread, NULL); clients[i].used = 0; }
            if (!clients[i].used) s = &clients[i];
        }
        if (!s)
        {
            static const char busy[] = "421 muitas conexões\r\n";
            send(c, busy, sizeof busy - 1, MSG_NOSIGNAL);
            close(c);
            continue;
        }
        memset(s, 0, sizeof *s);
        s->ctl = c;
        s->pasv = -1;
        strcpy(s->cwd, "/");
        pthread_mutex_lock(&lock);
        status.clients++;
        pthread_mutex_unlock(&lock);
        if (start_thread(&s->thread, serve, s)) s->used = 1;
        else
        {
            close(c);
            pthread_mutex_lock(&lock);
            status.clients--;
            pthread_mutex_unlock(&lock);
        }
    }
    return NULL;
}

int ftp_start(const char *root, const char *password, int port)
{
    struct sockaddr_in addr;
    int one = 1;

    if (listener >= 0) return 1;
    snprintf(base, sizeof base, "%s", root);
    snprintf(secret, sizeof secret, "%s", password);
    listener = socket(AF_INET, SOCK_STREAM, 0);
    if (listener < 0) return 0;
    setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
    memset(&addr, 0, sizeof addr);
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_ANY);
    addr.sin_port = htons((unsigned short)port);
    stopping = 0;
    wrong = 0;
    memset(&status, 0, sizeof status);
    if (bind(listener, (struct sockaddr *)&addr, sizeof addr) || listen(listener, 4) || !start_thread(&acceptor, wait_clients, NULL))
    {
        close(listener);
        listener = -1;
        return 0;
    }
    status.on = 1;
    return 1;
}

void ftp_stop(void)
{
    int i;

    if (listener < 0) return;
    stopping = 1;
    pthread_join(acceptor, NULL);
    for (i = 0; i < CLIENTS; i++)
        if (clients[i].used) { pthread_join(clients[i].thread, NULL); clients[i].used = 0; }
    close(listener);
    listener = -1;
    status.on = 0;
}

void ftp_get(ftp_status *out)
{
    pthread_mutex_lock(&lock);
    *out = status;
    pthread_mutex_unlock(&lock);
}
