/* Renders the LinkPC screen to PPM files on a PC. */
#include <stdio.h>
#include <string.h>
#include "../switch/source/ui.h"
int main(void)
{
    static uint32_t px[UI_W * UI_H];
    static ui_model m;
    static const char *names[] = { "espera", "recebendo", "reconectando", "erro", "pausado" };
    int k, i;
    m.address = "192.168.1.32"; m.pin = "4827"; m.t = 1.3; m.speed = 38.4;
    for (k = 0; k < 5; k++)
    {
        char path[64];
        FILE *f;
        memset(&m.st, 0, sizeof m.st);
        if (k == 3) { m.st.phase = LK_ERROR; snprintf(m.st.message, sizeof m.st.message, "Sem espaço no cartão: faltam 14.20 GB, livres 9.75 GB"); }
        else if (k)
        {
            m.st.phase = k == 1 ? LK_RECEIVING : k == 4 ? LK_PAUSED : LK_RECONNECTING;
            snprintf(m.st.name, sizeof m.st.name, "Jogo Exemplo/Content/Paks/pakchunk0-WindowsNoEditor.pak");
            m.st.total = 4LL << 30; m.st.off = 2900000000LL; m.st.gtotal = 9LL << 30; m.st.gdone = 1500000000LL;
            m.st.index = 12; m.st.count = 340;
        }
        ui_draw(px, &m);
        snprintf(path, sizeof path, "/tmp/%s.ppm", names[k]);
        f = fopen(path, "wb"); fprintf(f, "P6\n%d %d\n255\n", UI_W, UI_H);
        for (i = 0; i < UI_W * UI_H; i++) fwrite(&px[i], 1, 3, f);
        fclose(f);
    }
    memset(&m.st, 0, sizeof m.st);
    m.tab = 1;
    for (k = 0; k < 2; k++)
    {
        FILE *f;
        m.ftp.on = k; m.ftp.clients = 1; m.ftp.bytes = 412LL << 20; m.ftp_speed = 21.7;
        strcpy(m.ftp.log[2], "Computador conectado");
        strcpy(m.ftp.log[3], "Recebido: /switch/LinkPC.nro");
        strcpy(m.ftp.log[4], "Recebendo /GameNativePC-NX2/games/Exemplo/data.pak");
        ui_draw(px, &m);
        f = fopen(k ? "/tmp/ftpon.ppm" : "/tmp/ftpoff.ppm", "wb"); fprintf(f, "P6\n%d %d\n255\n", UI_W, UI_H);
        for (i = 0; i < UI_W * UI_H; i++) fwrite(&px[i], 1, 3, f);
        fclose(f);
    }
    return 0;
}
