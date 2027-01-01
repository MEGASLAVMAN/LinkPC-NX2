#include <math.h>
#include <stdio.h>
#include <string.h>
#include "ui.h"

typedef struct { int cp, off, w, h, x, y, adv; } glyph;
typedef struct { const glyph *g; int n; const unsigned char *px; int height; } font;
#include "font_data.h"

#define RGB(r, g, b) ((uint32_t)(r) | (uint32_t)(g) << 8 | (uint32_t)(b) << 16 | 0xFF000000u)
#define WHITE  RGB(255, 255, 255)
#define MUTED  RGB(168, 172, 214)
#define CYAN   RGB(56, 225, 255)
#define PINK   RGB(255, 72, 170)
#define GREEN  RGB(64, 232, 140)
#define ORANGE RGB(255, 170, 48)
#define RED    RGB(255, 84, 96)
#define CARD   RGB(30, 30, 66)
#define TRACK  RGB(16, 16, 40)

static uint32_t *fb;
static uint32_t back[UI_W * UI_H];
static int back_ready;

static uint32_t mix(uint32_t a, uint32_t b, int t) /* t 0..255 */
{
    uint32_t rb = ((a & 0xFF00FF) * (255 - t) + (b & 0xFF00FF) * t) >> 8;
    uint32_t g = ((a & 0x00FF00) * (255 - t) + (b & 0x00FF00) * t) >> 8;
    return (rb & 0xFF00FF) | (g & 0x00FF00) | 0xFF000000u;
}

static void blend(int x, int y, uint32_t c, int a)
{
    if (x >= 0 && x < UI_W && y >= 0 && y < UI_H && a > 0)
        fb[y * UI_W + x] = a >= 255 ? c : mix(fb[y * UI_W + x], c, a);
}

/* rounded rectangle, horizontal gradient c0 -> c1 */
static void rrect(int x, int y, int w, int h, int r, uint32_t c0, uint32_t c1)
{
    int i, j;

    if (w <= 0 || h <= 0) return;
    if (r > h / 2) r = h / 2;
    if (r > w / 2) r = w / 2;
    for (i = 0; i < w; i++)
    {
        uint32_t c = c0 == c1 ? c0 : mix(c0, c1, i * 255 / w);
        int dx = i < r ? r - i : i >= w - r ? i - (w - r - 1) : 0;
        for (j = 0; j < h; j++)
        {
            int dy = j < r ? r - j : j >= h - r ? j - (h - r - 1) : 0, a = 255;
            if (dx && dy)
            {
                float d = r + 0.5f - sqrtf((float)(dx * dx + dy * dy));
                a = d <= 0 ? 0 : d >= 1 ? 255 : (int)(d * 255);
            }
            blend(x + i, y + j, c, a);
        }
    }
}

static int next_cp(const char **s)
{
    const unsigned char *p = (const unsigned char *)*s;
    int cp = *p++, more = 0;

    if (cp >= 0xF0) { cp &= 7; more = 3; }
    else if (cp >= 0xE0) { cp &= 15; more = 2; }
    else if (cp >= 0xC0) { cp &= 31; more = 1; }
    while (more-- && (*p & 0xC0) == 0x80) cp = cp << 6 | (*p++ & 63);
    *s = (const char *)p;
    return cp;
}

static const glyph *find(const font *f, int cp)
{
    int i, q = 0;
    for (i = 0; i < f->n; i++)
    {
        if (f->g[i].cp == cp) return &f->g[i];
        if (f->g[i].cp == '?') q = i;
    }
    return &f->g[q];
}

static int width(const font *f, const char *s)
{
    int w = 0;
    while (*s) w += find(f, next_cp(&s))->adv;
    return w;
}

/* align: 0 left, 1 center, 2 right; max > 0 cuts the text with an ellipsis */
static void text(const font *f, int x, int y, const char *s, uint32_t color, int align, int max)
{
    int w = width(f, s), used = 0, cut = max > 0 && w > max, i, j;

    if (cut) w = max;
    if (align == 1) x -= w / 2;
    if (align == 2) x -= w;
    while (*s)
    {
        const glyph *g = find(f, next_cp(&s));
        if (cut && used + g->adv > max - width(f, "…")) { g = find(f, 0x2026); s = ""; }
        for (j = 0; j < g->h; j++)
            for (i = 0; i < g->w; i++)
                blend(x + g->x + i, y + g->y + j, color, f->px[g->off + j * g->w + i]);
        x += g->adv;
        used += g->adv;
    }
}

static void background(void)
{
    int x, y;
    for (y = 0; y < UI_H; y++)
        for (x = 0; x < UI_W; x++)
        {
            float a = hypotf(x - 180.f, y - 60.f) / 1100.f, b = hypotf(x - 1800.f, y - 1040.f) / 1200.f;
            uint32_t c = mix(RGB(14, 14, 36), RGB(30, 16, 58), y * 255 / UI_H);
            if (a < 1) c = mix(c, RGB(0, 96, 140), (int)((1 - a) * (1 - a) * 170));
            if (b < 1) c = mix(c, RGB(150, 24, 110), (int)((1 - b) * (1 - b) * 170));
            back[y * UI_W + x] = c;
        }
    back_ready = 1;
}

static void progress(int x, int y, int w, int h, double part, uint32_t c0, uint32_t c1, double t)
{
    int fill, i, j;

    rrect(x, y, w, h, h / 2, TRACK, TRACK);
    if (part > 1) part = 1;
    fill = (int)(w * part);
    if (part <= 0) return;
    if (fill < h) fill = h;
    rrect(x, y, fill, h, h / 2, c0, c1);
    /* moving diagonal stripes */
    for (j = 4; j < h - 4; j++)
        for (i = h / 2; i < fill - h / 2; i++)
            if (((i + j - (int)(t * 90)) % 56 + 56) % 56 < 22) blend(x + i, y + j, WHITE, 46);
}

static void duration(char *out, size_t cap, double s)
{
    int v = (int)s;
    if (v >= 3600) snprintf(out, cap, "%d h %02d min", v / 3600, v / 60 % 60);
    else if (v >= 60) snprintf(out, cap, "%d min %02d s", v / 60, v % 60);
    else snprintf(out, cap, "%d s", v);
}

/* the two tabs, under the title on the right */
static void tabs(int tab, int ftp_on)
{
    static const char *names[2] = { "L   Transferência", "FTP   R" };
    int i, x = 1840;

    for (i = 1; i >= 0; i--)
    {
        int w = width(&font_s, names[i]) + 60;
        x -= w;
        rrect(x, 166, w, 46, 23, tab == i ? RGB(96, 48, 196) : CARD, tab == i ? RGB(196, 40, 150) : CARD);
        text(&font_s, x + w / 2, 172, names[i], tab == i ? WHITE : MUTED, 1, 0);
        if (i == 1 && ftp_on) rrect(x + 14, 183, 12, 12, 6, GREEN, GREEN);
        x -= 14;
    }
}

static void ftp_screen(const ui_model *m, int online)
{
    const ftp_status *f = &m->ftp;
    char line[300];
    int i;

    rrect(80, 226, 1000, 330, 36, CARD, CARD);
    rrect(80, 226, 14, 330, 7, CYAN, CYAN);
    text(&font_m, 140, 262, "ENDEREÇO FTP", MUTED, 0, 0);
    if (online) snprintf(line, sizeof line, "%s", m->address);
    else snprintf(line, sizeof line, "sem rede");
    text(&font_l, 580, 350, line, !online ? RED : f->on ? WHITE : MUTED, 1, 940);
    snprintf(line, sizeof line, "Porta %d  ·  Usuário %s  ·  Senha %s", FTP_PORT, FTP_USER, m->pin);
    text(&font_s, 580, 490, line, MUTED, 1, 940);

    rrect(1120, 226, 720, 330, 36, CARD, CARD);
    rrect(1120, 226, 14, 330, 7, f->on ? GREEN : PINK, f->on ? GREEN : PINK);
    text(&font_m, 1180, 262, "SERVIDOR", MUTED, 0, 0);
    text(&font_l, 1480, 340, f->on ? "LIGADO" : "DESLIGADO", f->on ? GREEN : MUTED, 1, 660);
    rrect(1250, 460, 460, 72, 36, RGB(96, 48, 196), RGB(196, 40, 150));
    text(&font_m, 1480, 471, f->on ? "A   Desligar" : "A   Ligar", WHITE, 1, 0);

    rrect(80, 596, 1760, 384, 36, CARD, CARD);
    if (m->ftp_failed) text(&font_m, 960, 750, "Não consegui abrir a porta do FTP", RED, 1, 0);
    else if (!f->on)
    {
        text(&font_m, 960, 700, "Aperte A para ligar o FTP", WHITE, 1, 0);
        text(&font_m, 960, 766, "ele dá acesso ao cartão inteiro, com o código como senha", MUTED, 1, 0);
    }
    else
    {
        snprintf(line, sizeof line, "%d conectado(s)", f->clients);
        text(&font_m, 140, 626, line, f->clients ? CYAN : MUTED, 0, 0);
        snprintf(line, sizeof line, "%.1f MB/s  ·  %.1f MB no total", m->ftp_speed, f->bytes / 1048576.0);
        text(&font_m, 1780, 626, line, WHITE, 2, 0);
        for (i = 0; i < FTP_LINES; i++)
            text(&font_s, 140, 704 + i * 52, f->log[i], i == FTP_LINES - 1 ? WHITE : MUTED, 0, 1640);
        if (f->locked) text(&font_m, 960, 910, "Muitas senhas erradas: desligue e ligue", RED, 1, 0);
    }
}

void ui_draw(uint32_t *px, const ui_model *m)
{
    const lk_status *st = &m->st;
    const char *label;
    char line[900], eta[40];
    uint32_t accent;
    int i, w, online = m->address[0] != 0;
    int active = st->phase == LK_RECEIVING || st->phase == LK_VERIFYING || st->phase == LK_RECONNECTING || st->phase == LK_PAUSED;
    float pulse = 0.5f + 0.5f * sinf((float)m->t * 3.2f);

    if (!back_ready) background();
    fb = px;
    memcpy(fb, back, sizeof back);

    if (!online) { label = "SEM REDE"; accent = RED; }
    else if (m->tab == 1) { label = m->ftp.on ? "FTP LIGADO" : "FTP DESLIGADO"; accent = m->ftp.on ? GREEN : MUTED; }
    else if (st->phase == LK_PAUSED) { label = "PAUSADO"; accent = ORANGE; }
    else if (st->phase == LK_RECONNECTING || st->stalled) { label = "RECONECTANDO..."; accent = ORANGE; }
    else if (st->phase == LK_RECEIVING) { label = "RECEBENDO"; accent = CYAN; }
    else if (st->phase == LK_VERIFYING) { label = "VERIFICANDO"; accent = GREEN; }
    else if (st->phase == LK_DONE) { label = "CONCLUÍDO"; accent = GREEN; }
    else if (st->phase == LK_ERROR) { label = "ATENÇÃO"; accent = RED; }
    else { label = "AGUARDANDO O PC"; accent = GREEN; }

    /* header */
    text(&font_l, 80, 44, "LinkPC", WHITE, 0, 0);
    text(&font_l, 80 + width(&font_l, "LinkPC "), 44, "NX2", CYAN, 0, 0);
    text(&font_s, 86, 158, "by MEGASLAVMAN  ·  " LK_VERSION, MUTED, 0, 0);
    w = width(&font_m, label) + 130;
    rrect(1840 - w, 72, w, 84, 42, CARD, CARD);
    rrect(1840 - w + 36, 72 + 30, 24, 24, 12, mix(CARD, accent, 130 + (int)(125 * pulse)), mix(CARD, accent, 130 + (int)(125 * pulse)));
    text(&font_m, 1840 - w + 82, 89, label, accent, 0, 0);

    tabs(m->tab, m->ftp.on);
    if (m->tab == 1)
    {
        ftp_screen(m, online);
        if (active)
        {
            text(&font_s, 960, 990, "O DropLink está enviando: aperte L para ver", CYAN, 1, 0);
        }
        text(&font_s, 80, 1018, "Tela sempre acesa", ORANGE, 0, 0);
        text(&font_s, 1840, 1018, "(L) Transferência   ·   (+) Sair", MUTED, 2, 0);
        return;
    }

    /* address card */
    rrect(80, 226, 1000, 330, 36, CARD, CARD);
    rrect(80, 226, 14, 330, 7, CYAN, CYAN);
    text(&font_m, 140, 262, "IP DO SWITCH", MUTED, 0, 0);
    text(&font_l, 580, 350, online ? m->address : "sem rede", online ? WHITE : RED, 1, 940);
    text(&font_s, 580, 490, "O DropLink acha este IP sozinho", MUTED, 1, 0);

    /* code card */
    rrect(1120, 226, 720, 330, 36, CARD, CARD);
    rrect(1120, 226, 14, 330, 7, PINK, PINK);
    text(&font_m, 1180, 262, "CÓDIGO", MUTED, 0, 0);
    for (i = 0; i < 4; i++)
    {
        char d[2] = { m->pin[i], 0 };
        int x = 1166 + i * 160;
        rrect(x, 330, 144, 190, 28, RGB(96, 48, 196), RGB(196, 40, 150));
        text(&font_xl, x + 72, 330, d, WHITE, 1, 0);
    }

    /* transfer card */
    rrect(80, 596, 1760, 384, 36, CARD, CARD);
    if (active || st->phase == LK_DONE)
    {
        long long gtotal = st->gtotal > 0 ? st->gtotal : st->total;
        long long gdone = st->gtotal > 0 ? st->gdone + st->off : st->off;
        double part = st->phase == LK_DONE ? 1 : gtotal > 0 ? (double)gdone / gtotal : 0;
        uint32_t c0 = accent == ORANGE ? ORANGE : accent == GREEN ? GREEN : CYAN;
        uint32_t c1 = accent == ORANGE ? RGB(255, 110, 48) : accent == GREEN ? RGB(40, 200, 200) : PINK;

        text(&font_m, 140, 626, st->name, WHITE, 0, 1300);
        if (st->count > 0)
        {
            snprintf(line, sizeof line, "arquivo %d de %d", st->index, st->count);
            text(&font_s, 1780, 638, line, MUTED, 2, 0);
        }
        snprintf(line, sizeof line, "%d%%", (int)(part * 100));
        text(&font_l, 1780, 690, line, accent == ORANGE ? ORANGE : WHITE, 2, 0);
        progress(140, 712, 1360, 62, part, c0, c1, m->t);
        if (st->total > 0) progress(140, 800, 1640, 16, (double)st->off / st->total, MUTED, MUTED, 0);

        snprintf(line, sizeof line, "%.2f de %.2f GB", gdone / 1073741824.0, gtotal / 1073741824.0);
        text(&font_m, 140, 846, line, WHITE, 0, 0);
        if (st->phase == LK_DONE) snprintf(line, sizeof line, "Jogo completo e conferido");
        else if (st->phase == LK_VERIFYING) snprintf(line, sizeof line, "Conferindo o que foi gravado");
        else if (st->phase == LK_PAUSED) snprintf(line, sizeof line, "Pausado no PC");
        else if (accent == ORANGE) snprintf(line, sizeof line, "A rede parou; o envio continua sozinho");
        else
        {
            if (m->speed > 0.05) duration(eta, sizeof eta, (gtotal - gdone) / (m->speed * 1048576.0));
            else snprintf(eta, sizeof eta, "calculando");
            snprintf(line, sizeof line, "%.1f MB/s  ·  faltam %s", m->speed, eta);
        }
        text(&font_m, 1780, 846, line, accent == CYAN ? CYAN : accent, 2, 0);
    }
    else
    {
        text(&font_m, 960, 660, "Abra o DropLink no PC", WHITE, 1, 0);
        text(&font_m, 960, 726, "arraste a pasta do jogo e digite o código", MUTED, 1, 0);
        for (i = 0; i < 7; i++)
        {
            float s = 0.5f + 0.5f * sinf((float)m->t * 4.0f - i * 0.75f);
            int d = 18 + (int)(22 * s);
            uint32_t c = mix(CYAN, PINK, i * 255 / 6);
            rrect(960 + (i - 3) * 70 - d / 2, 860 - d / 2, d, d, d / 2, c, c);
        }
    }
    if (st->message[0]) text(&font_s, 960, 924, st->message, st->phase == LK_ERROR ? RED : MUTED, 1, 1660);

    /* footer */
    text(&font_s, 80, 1018, "Tela sempre acesa  ·  NÃO aperte POWER durante o envio", ORANGE, 0, 0);
    text(&font_s, 1840, 1018, "Pasta /GameNativePC-NX2/games   ·   (+) Sair", MUTED, 2, 0);
}
