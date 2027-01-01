/* LinkPC NX2 - a small HTTP server that writes files under one folder, block by block, checking SHA-256.
 * POSIX; also builds on a PC for tests.
 *
 *   POST /hello            body "size<TAB>path" per file: checks code, version, paths and space before anything is sent
 *   POST /open?p&total     prepares "path.part"; answers how many bytes of it are there
 *   GET  /hashes?p&from&n  SHA-256 of blocks as read back from the card
 *   PUT  /block?p&off      one block with its X-Sha256; written only if it matches
 *   POST /commit?p&total   renames "path.part" to "path"
 *   GET  /done?more=n      the whole game has arrived and been checked; n games still to come
 *                          (failed=1 with more=0: the queue ended with a game missing)
 *                          exe=Folder/game.exe&name=..: list the game in GameNativePC
 *   GET  /pause            the PC stopped between two blocks
 */
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/statvfs.h>
#include <sys/time.h>
#include <unistd.h>
#ifdef __SWITCH__
#include <switch.h>
#endif
#include "server.h"
#include "sha.h"

#ifndef MSG_NOSIGNAL
#define MSG_NOSIGNAL 0
#endif

/* files from this size on need a "concatenation file" on FAT32 cards */
#define BIG_FILE 0xFFFF0000LL
#define IDLE_LIMIT_MS 10000
#define LIST_LIMIT (32LL << 20)

static unsigned char block[LK_BLOCK] __attribute__((aligned(0x1000)));

typedef struct {
    int fd;
    char head[8192];
    size_t used, pos;            /* bytes of head[] read, and how many of them were consumed */
    long long len;               /* Content-Length still to be read */
} request;

static void send_all(int fd, const char *p, size_t n)
{
    while (n)
    {
        ssize_t w = send(fd, p, n, MSG_NOSIGNAL);
        if (w <= 0) return;
        p += w;
        n -= (size_t)w;
    }
}

/* returns 1 when the connection may be used again */
static int reply(int fd, int status, const char *text)
{
    char head[256];
    int keep = status == 200 || status == 422;

    snprintf(head, sizeof head, "HTTP/1.1 %d X\r\nContent-Type: text/plain; charset=utf-8\r\nConnection: %s\r\nContent-Length: %zu\r\n\r\n",
             status, keep ? "keep-alive" : "close", strlen(text));
    send_all(fd, head, strlen(head));
    send_all(fd, text, strlen(text));
    return keep;
}

static int refuse(lk_status *st, int fd, int status, const char *wire, const char *screen)
{
    st->phase = LK_ERROR;
    snprintf(st->message, sizeof st->message, "%s", screen);
    return reply(fd, status, wire);
}

/* waits for data in short steps so the screen keeps moving; gives up after IDLE_LIMIT_MS of silence */
static ssize_t read_some(int fd, void *to, size_t cap, const lk_config *cfg, lk_status *st)
{
    int idle = 0;

    for (;;)
    {
        struct pollfd p = { fd, POLLIN, 0 };
        int r = poll(&p, 1, 100);

        if (r > 0)
        {
            st->stalled = 0;
            return recv(fd, to, cap, 0);
        }
        if (r < 0 && errno != EINTR) return -1;
        idle += 100;
        st->stalled = idle >= 2000;
        if (idle >= IDLE_LIMIT_MS || (cfg->tick && cfg->tick(st, cfg->ctx))) return -1;
    }
}

/* reads up to n bytes of the request body; returns how many arrived */
static size_t read_body(request *rq, void *to, size_t n, const lk_config *cfg, lk_status *st)
{
    size_t got = 0;

    if ((long long)n > rq->len) n = (size_t)rq->len;
    if (rq->used > rq->pos)
    {
        got = rq->used - rq->pos < n ? rq->used - rq->pos : n;
        memcpy(to, rq->head + rq->pos, got);
        rq->pos += got;
    }
    while (got < n)
    {
        ssize_t r = read_some(rq->fd, (char *)to + got, n - got, cfg, st);
        if (r <= 0) break;
        got += (size_t)r;
    }
    rq->len -= (long long)got;
    return got;
}

static int hexval(char c)
{
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

/* finds "key=" in the query and percent-decodes it into out; returns 0 if absent or too long */
static int query_value(const char *query, const char *key, char *out, size_t cap)
{
    size_t klen = strlen(key), n = 0;
    const char *p = query;

    while (p && *p)
    {
        if (!strncmp(p, key, klen) && p[klen] == '=')
        {
            for (p += klen + 1; *p && *p != '&'; p++)
            {
                char c = *p;
                if (c == '%' && hexval(p[1]) >= 0 && hexval(p[2]) >= 0)
                {
                    c = (char)(hexval(p[1]) * 16 + hexval(p[2]));
                    p += 2;
                    if (!c) return 0;
                }
                if (n + 1 >= cap) return 0;
                out[n++] = c;
            }
            out[n] = 0;
            return 1;
        }
        p = strchr(p, '&');
        if (p) p++;
    }
    return 0;
}

static long long query_number(const char *query, const char *key, long long other)
{
    char v[32];
    return query_value(query, key, v, sizeof v) ? strtoll(v, NULL, 10) : other;
}

/* a relative path that stays inside the root and is valid on FAT/exFAT */
static int path_ok(const char *p)
{
    const char *start = p;

    if (!*p || strlen(p) > 700) return 0;
    for (;; p++)
    {
        unsigned char c = (unsigned char)*p;
        if (c == '/' || !c)
        {
            size_t len = (size_t)(p - start);
            /* no empty part, no "." or "..", no trailing dot or space */
            if (!len || p[-1] == '.' || p[-1] == ' ') return 0;
            if (!c) return 1;
            start = p + 1;
            continue;
        }
        if (c < 32 || strchr("\\:*?\"<>|", c)) return 0;
    }
}

static long long file_size(const char *path)
{
    struct stat st;
    if (stat(path, &st) || S_ISDIR(st.st_mode)) return -1;
    return (long long)st.st_size;
}

/* creates every folder of the path, except the last part */
static void make_parents(char *path)
{
    char *p = strchr(path, '/');
    while (p && (p = strchr(p + 1, '/')))
    {
        *p = 0;
        mkdir(path, 0777);
        *p = '/';
    }
}

static long long free_bytes(const char *path)
{
    struct statvfs v;
    if (statvfs(path, &v)) return -1;
    return (long long)v.f_bavail * (long long)v.f_frsize;
}

/* the list of files is checked as a whole before the first byte of the game is accepted */
static int hello(request *rq, const lk_config *cfg, lk_status *st)
{
    static char line[1100];
    char final[1100], part[1120], text[256], probe[600];
    size_t n = 0;
    long long need = 0, total = 0, room;
    int files = 0, fd = rq->fd, out;
    char c;

    if (rq->len <= 0 || rq->len > LIST_LIMIT) return refuse(st, fd, 400, "lista de arquivos inválida", "Lista de arquivos inválida");
    while (rq->len > 0)
    {
        static char chunk[65536];
        size_t got = read_body(rq, chunk, sizeof chunk, cfg, st), i;

        if (!got) return 0;
        for (i = 0; i < got; i++)
        {
            char *tab;
            long long size, have;

            c = chunk[i];
            if (c != '\n')
            {
                if (n + 1 < sizeof line) line[n++] = c;
                continue;
            }
            line[n] = 0;
            n = 0;
            tab = strchr(line, '\t');
            size = strtoll(line, NULL, 10);
            if (!tab || size < 0 || !path_ok(tab + 1))
            {
                snprintf(text, sizeof text, "nome de arquivo que o cartão não aceita: %.150s", tab ? tab + 1 : line);
                return refuse(st, fd, 400, text, text);
            }
            snprintf(final, sizeof final, "%s%s", cfg->root, tab + 1);
            snprintf(part, sizeof part, "%s.part", final);
            have = file_size(part);
            if (have < 0) have = file_size(final);
            if (have < 0) have = 0;
            if (size > have) need += size - have;
            total += size;
            files++;
        }
    }
    snprintf(probe, sizeof probe, "%s.linkpc-test", cfg->root);
    out = open(probe, O_WRONLY | O_CREAT | O_TRUNC, 0666);
    if (out < 0 || write(out, "ok", 2) != 2)
    {
        if (out >= 0) close(out);
        return refuse(st, fd, 500, "o Switch não consegue gravar no cartão", "Não consigo gravar no cartão");
    }
    close(out);
    unlink(probe);
    room = free_bytes(cfg->root);
    if (room >= 0 && need > room)
    {
        snprintf(text, sizeof text, "Sem espaço no cartão: faltam %.2f GB, livres %.2f GB", need / 1073741824.0, room / 1073741824.0);
        return refuse(st, fd, 507, text, text);
    }
    st->phase = LK_RECEIVING;
    st->message[0] = 0;
    st->count = files;
    st->index = 0;
    st->gdone = st->off = st->total = 0;
    st->gtotal = total;
    st->bad_blocks = 0;
    snprintf(st->name, sizeof st->name, "Conferido, começando...");
    snprintf(text, sizeof text, "ok\nfree=%lld\nneed=%lld\nblock=%d\n", room, need, LK_BLOCK);
    return reply(fd, 200, text);
}

static void show_file(lk_status *st, const char *rel, const char *query, long long total)
{
    snprintf(st->name, sizeof st->name, "%s", rel);
    st->total = total;
    st->index = (int)query_number(query, "n", st->index);
    st->count = (int)query_number(query, "count", st->count);
    st->gdone = query_number(query, "gdone", st->gdone);
    st->gtotal = query_number(query, "gtotal", st->gtotal);
}

static int open_part(int fd, lk_status *st, const char *rel, const char *query, const char *final, char *part)
{
    long long total = query_number(query, "total", -1), have;
    char text[64];
    int out;

    if (total < 0) return reply(fd, 400, "tamanho inválido");
    make_parents(part);
    have = file_size(part);
    if (have > total) { unlink(part); have = -1; }
    if (have < 0 && file_size(final) == total && !rename(final, part)) have = total; /* already there: check it */
    if (have < 0)
    {
        unlink(final);
#ifdef __SWITCH__
        if (total >= BIG_FILE) fsdevCreateFile(part, 0, FsCreateOption_BigFile);
#endif
        out = open(part, O_WRONLY | O_CREAT, 0666);
        if (out < 0) return refuse(st, fd, 500, "não consegui criar o arquivo no cartão", "Não consegui criar o arquivo no cartão");
        close(out);
        have = 0;
    }
    show_file(st, rel, query, total);
    st->phase = LK_RECEIVING;
    st->off = 0;
    snprintf(text, sizeof text, "have=%lld\n", have);
    return reply(fd, 200, text);
}

static int hashes(int fd, const lk_config *cfg, lk_status *st, const char *query, const char *part)
{
    static char text[64 * 66 + 1];
    long long from = query_number(query, "from", 0), size = file_size(part);
    int count = (int)query_number(query, "n", 1), i, in;
    size_t used = 0;

    if (from < 0 || count < 1 || count > 64 || size < 0) return reply(fd, 400, "pedido inválido");
    in = open(part, O_RDONLY);
    if (in < 0 || lseek(in, (off_t)(from * LK_BLOCK), SEEK_SET) < 0)
    {
        if (in >= 0) close(in);
        return refuse(st, fd, 500, "não consegui ler o cartão", "Não consegui ler o cartão");
    }
    st->phase = LK_VERIFYING;
    for (i = 0; i < count && (from + i) * LK_BLOCK < size; i++)
    {
        long long left = size - (from + i) * LK_BLOCK;
        size_t want = left < LK_BLOCK ? (size_t)left : LK_BLOCK, got = 0;

        while (got < want)
        {
            ssize_t n = read(in, block + got, want - got);
            if (n <= 0) break;
            got += (size_t)n;
        }
        if (got != want) break;
        sha256_hex(block, got, text + used);
        used += 64;
        text[used++] = '\n';
        if (cfg->tick && cfg->tick(st, cfg->ctx)) break;
    }
    close(in);
    text[used] = 0;
    return reply(fd, 200, text);
}

static int put_block(request *rq, const lk_config *cfg, lk_status *st, const char *query, const char *part, const char *sha)
{
    long long off = query_number(query, "off", -1), len = rq->len, size = file_size(part);
    char got_sha[65];
    int out, fd = rq->fd;
    size_t got = 0;

    if (off < 0 || off % LK_BLOCK || len <= 0 || len > LK_BLOCK || size < 0 || off > size || off + len > st->total)
        return reply(fd, 400, "bloco inválido");
    st->phase = LK_RECEIVING;
    while (rq->len > 0)
    {
        size_t step = rq->len < 0x40000 ? (size_t)rq->len : 0x40000, n = read_body(rq, block + got, step, cfg, st);
        got += n;
        st->off = off + (long long)got;
        st->session += (long long)n;
        if (n < step || (cfg->tick && cfg->tick(st, cfg->ctx)))
        {
            st->phase = LK_RECONNECTING;
            st->off = off;
            return 0;
        }
    }
    sha256_hex(block, got, got_sha);
    if (strcasecmp(got_sha, sha))
    {
        st->bad_blocks++;
        st->off = off;
        return reply(fd, 422, "bloco corrompido no caminho");
    }
    out = open(part, O_WRONLY, 0666);
    if (out < 0 || lseek(out, (off_t)off, SEEK_SET) < 0 || write(out, block, got) != (ssize_t)got)
    {
        if (out >= 0) close(out);
        return refuse(st, fd, 500, "erro ao gravar no cartão", "Erro ao gravar no cartão");
    }
    if (close(out)) return refuse(st, fd, 500, "erro ao gravar no cartão", "Erro ao gravar no cartão");
    return reply(fd, 200, "ok\n");
}

/* Adds the game to GameNativePC's menu: one line "Name|program|cover|env", the program as a path
 * of the card without "sdmc:". The cover stays empty, the menu finds it. A program already listed
 * is left alone, and nothing is ever rewritten: the new line goes at the end.
 * 1 added, 0 already there, -1 the list is full or cannot be written. */
static int list_game(const char *list, const char *program, const char *name)
{
    char line[1200], clean[200];
    int n = 0, newline = 1;
    size_t i, length = strlen(program);
    FILE *f = fopen(list, "r");

    if (f)
    {
        while (fgets(line, sizeof line, f))
        {
            char *p = strchr(line, '|');

            newline = strchr(line, '\n') != NULL;
            if (line[0] == '#' || line[0] == '\n' || line[0] == '\r' || !p) continue;
            if (!strncasecmp(p + 1, program, length) && strchr("|\r\n", p[1 + length])) { fclose(f); return 0; }
            n++;
        }
        fclose(f);
    }
    if (n >= 32) return -1; /* GameNativePC shows 32 */
    snprintf(clean, sizeof clean, "%s", name);
    for (i = 0; clean[i]; i++)
        if (clean[i] == '|' || (unsigned char)clean[i] < 32) clean[i] = ' ';
    snprintf(line, sizeof line, "%s", list);
    make_parents(line);
    if (!(f = fopen(list, "a"))) return -1;
    fprintf(f, "%s%s|%s||\n", newline ? "" : "\n", clean, program);
    return fclose(f) ? -1 : 1;
}

int lk_handle(int fd, const lk_config *cfg, lk_status *st)
{
    static request rq;
    char *end = NULL, *line, *next, *url, *query, rel[768], final[1100], part[1120], text[128];
    char method[8] = "", pin[16] = "", sha[80] = "";
    int proto = 0;

    rq.fd = fd;
    rq.used = rq.pos = 0;
    rq.len = 0;
    while (!end)
    {
        ssize_t n;
        if (rq.used >= sizeof rq.head - 1) return reply(fd, 431, "cabeçalho grande demais");
        n = read_some(fd, rq.head + rq.used, sizeof rq.head - 1 - rq.used, cfg, st);
        st->stalled = 0;
        if (n <= 0) return 0;
        rq.used += (size_t)n;
        rq.head[rq.used] = 0;
        end = strstr(rq.head, "\r\n\r\n");
    }
    *end = 0;
    rq.pos = (size_t)(end + 4 - rq.head);

    next = strstr(rq.head, "\r\n");
    if (next) { *next = 0; next += 2; }
    url = strchr(rq.head, ' ');
    if (!url || (size_t)(url - rq.head) >= sizeof method) return 0;
    memcpy(method, rq.head, (size_t)(url - rq.head));
    url++;
    line = strchr(url, ' ');
    if (line) *line = 0;
    query = strchr(url, '?');
    if (query) *query++ = 0;

    for (line = next; line; line = next)
    {
        const char *v;
        next = strstr(line, "\r\n");
        if (next) { *next = 0; next += 2; }
        v = strchr(line, ':');
        if (!v) continue;
        for (v++; *v == ' '; v++) {}
        if (!strncasecmp(line, "Content-Length:", 15)) rq.len = strtoll(v, NULL, 10);
        else if (!strncasecmp(line, "X-Pin:", 6)) snprintf(pin, sizeof pin, "%s", v);
        else if (!strncasecmp(line, "X-Proto:", 8)) proto = atoi(v);
        else if (!strncasecmp(line, "X-Sha256:", 9)) snprintf(sha, sizeof sha, "%s", v);
    }

    if (st->bad_pin >= 5) return refuse(st, fd, 403, "bloqueado: feche e abra o LinkPC", "Bloqueado: feche e abra o LinkPC");
    if (strcmp(pin, cfg->pin))
    {
        st->bad_pin++;
        return refuse(st, fd, 401, "código errado", st->bad_pin >= 5 ? "Bloqueado: feche e abra o LinkPC" : "O PC mandou um código errado");
    }
    st->bad_pin = 0;
    if (proto != LK_PROTO)
    {
        snprintf(text, sizeof text, "versões diferentes: atualize o DropLink e o LinkPC (%s)", LK_VERSION);
        return refuse(st, fd, 426, text, text);
    }

    if (!strcmp(method, "POST") && !strcmp(url, "/hello")) return hello(&rq, cfg, st);
    if (!strcmp(method, "GET") && !strcmp(url, "/done"))
    {
        int last = query_number(query, "more", 0) <= 0, bad = last && query_number(query, "failed", 0) > 0;

        st->phase = bad ? LK_ERROR : LK_DONE;
        snprintf(st->message, sizeof st->message, "%s", bad ? "A fila terminou com erro: veja no PC" : "");
        if (last) { st->finished_bad = bad; st->finished++; }
        if (cfg->list && query_value(query, "exe", rel, sizeof rel) && path_ok(rel))
        {
            char name[200] = "";

            snprintf(final, sizeof final, "%s%s", cfg->root, rel);
            if (!query_value(query, "name", name, sizeof name)) snprintf(name, sizeof name, "%.190s", rel);
            if (file_size(final) >= 0)
            {
                const char *program = !strncmp(final, "sdmc:", 5) ? final + 5 : final;
                int listed = list_game(cfg->list, program, name);

                if (listed < 0) snprintf(st->message, sizeof st->message, "Não coube na lista do GameNativePC (máximo 32)");
                return reply(fd, 200, listed > 0 ? "listed\n" : listed == 0 ? "already\n" : "full\n");
            }
        }
        return reply(fd, 200, "ok\n");
    }
    if (!strcmp(method, "GET") && !strcmp(url, "/pause"))
    {
        st->phase = LK_PAUSED;
        return reply(fd, 200, "ok\n");
    }
    if (!query || !query_value(query, "p", rel, sizeof rel) || !path_ok(rel)) return reply(fd, 400, "nome de arquivo inválido");
    snprintf(final, sizeof final, "%s%s", cfg->root, rel);
    snprintf(part, sizeof part, "%s.part", final);

    if (!strcmp(method, "POST") && !strcmp(url, "/open")) return open_part(fd, st, rel, query, final, part);
    if (!strcmp(method, "GET") && !strcmp(url, "/hashes")) return hashes(fd, cfg, st, query, part);
    if (!strcmp(method, "PUT") && !strcmp(url, "/block")) return put_block(&rq, cfg, st, query, part, sha);
    if (!strcmp(method, "POST") && !strcmp(url, "/commit"))
    {
        long long total = query_number(query, "total", -1);
        if (file_size(part) != total)
        {
            if (file_size(final) == total) return reply(fd, 200, "ok\n"); /* the answer got lost last time */
            return reply(fd, 409, "arquivo incompleto");
        }
        unlink(final);
        if (rename(part, final)) return refuse(st, fd, 500, "não consegui renomear o arquivo", "Não consegui renomear o arquivo");
        st->gdone += total;
        st->arrived++;
        st->off = st->total = 0; /* keeps the overall bar steady */
        return reply(fd, 200, "ok\n");
    }
    return reply(fd, 404, "pedido desconhecido");
}

void lk_accept(int fd)
{
    struct timeval tv = { 10, 0 };
    int one = 1;

    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof tv);
    setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof tv);
    setsockopt(fd, SOL_SOCKET, SO_KEEPALIVE, &one, sizeof one);
}

int lk_listen(int port)
{
    struct sockaddr_in addr;
    int one = 1, s = socket(AF_INET, SOCK_STREAM, 0);

    if (s < 0) return -1;
    setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
    memset(&addr, 0, sizeof addr);
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_ANY);
    addr.sin_port = htons((unsigned short)port);
    if (bind(s, (struct sockaddr *)&addr, sizeof addr) || listen(s, 4)) { close(s); return -1; }
    return s;
}

int lk_discovery_open(int port)
{
    struct sockaddr_in addr;
    int one = 1, s = socket(AF_INET, SOCK_DGRAM, 0);

    if (s < 0) return -1;
    setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
    memset(&addr, 0, sizeof addr);
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_ANY);
    addr.sin_port = htons((unsigned short)port);
    if (bind(s, (struct sockaddr *)&addr, sizeof addr)) { close(s); return -1; }
    return s;
}

void lk_discovery_answer(int fd)
{
    static const char hello_text[] = "LINKPC-NX2 " LK_VERSION;
    struct sockaddr_in from;
    socklen_t len = sizeof from;
    char msg[32];
    ssize_t n = recvfrom(fd, msg, sizeof msg, 0, (struct sockaddr *)&from, &len);

    if (n == (ssize_t)strlen(LK_HELLO) && !memcmp(msg, LK_HELLO, (size_t)n))
        sendto(fd, hello_text, strlen(hello_text), 0, (struct sockaddr *)&from, len);
}
