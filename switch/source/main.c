/* LinkPC NX2 - Switch 2 app: shows the address and the code, and receives games from the PC.
 * The network runs on its own thread; the main thread draws. */
#include <arpa/inet.h>
#include <malloc.h>
#include <math.h>
#include <poll.h>
#include <stdio.h>
#include <string.h>
#include <time.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <unistd.h>
#include <switch.h>
#include "ftp.h"
#include "server.h"
#include "sounds_data.h"
#include "ui.h"

#define ROOT "sdmc:/GameNativePC-NX2/games/"

static char pin[8];
static volatile bool quit;
static Mutex lock;
static lk_status shared;          /* copy of the server state for the screen */
static char address[64];

static double seconds(void) { return (double)armTicksToNs(armGetSystemTick()) / 1e9; }

static void publish(const lk_status *st)
{
    mutexLock(&lock);
    shared = *st;
    mutexUnlock(&lock);
}

static int tick(const lk_status *st, void *ctx)
{
    (void)ctx;
    publish(st);
    return quit;
}

static void network(void *arg)
{
    static lk_status st;
    lk_config cfg = { ROOT, pin, tick, NULL, "sdmc:/GameNativePC-NX2/wine/games.txt" };
    int listener = -1, finder = -1, client = -1;
    double last_request = 0;
    u32 ip = 0, bound = 0;
    double checked = -10;

    (void)arg;
    while (!quit)
    {
        struct pollfd p[3];

        /* if the network goes away or the address changes, the sockets are opened again */
        if (seconds() - checked >= 1)
        {
            checked = seconds();
            if (R_FAILED(nifmGetCurrentIpAddress(&ip))) ip = 0;
            if (ip != bound || (ip && listener < 0))
            {
                if (listener >= 0) close(listener);
                if (finder >= 0) close(finder);
                if (client >= 0) close(client);
                listener = finder = client = -1;
                if (ip)
                {
                    listener = lk_listen(LK_PORT);
                    finder = lk_discovery_open(LK_PORT);
                }
                bound = ip;
                mutexLock(&lock);
                if (ip)
                {
                    struct in_addr a = { ip };
                    snprintf(address, sizeof address, "%s", inet_ntoa(a));
                }
                else address[0] = 0;
                mutexUnlock(&lock);
            }
        }
        if (listener < 0) { svcSleepThread(100000000); continue; }
        p[0] = (struct pollfd){ listener, POLLIN, 0 };
        p[1] = (struct pollfd){ finder, POLLIN, 0 };     /* poll ignores negative descriptors */
        p[2] = (struct pollfd){ client, POLLIN, 0 };
        if (poll(p, 3, 100) <= 0)
        {
            if (client >= 0 && seconds() - last_request > 60) { close(client); client = -1; }
            continue;
        }
        if (finder >= 0 && (p[1].revents & POLLIN)) lk_discovery_answer(finder);
        if (p[0].revents & (POLLERR | POLLHUP | POLLNVAL)) { close(listener); listener = -1; continue; }
        if (p[0].revents & POLLIN)
        {
            /* the newest connection wins: the old one is dead if the PC opened another */
            int c = accept(listener, NULL, NULL);
            if (c < 0) { close(listener); listener = -1; continue; }
            if (client >= 0) close(client);
            client = c;
            lk_accept(client);
            last_request = seconds();
            continue;
        }
        if (client >= 0 && p[2].revents)
        {
            if (!lk_handle(client, &cfg, &st)) { close(client); client = -1; }
            last_request = seconds();
            publish(&st);
        }
    }
    if (client >= 0) close(client);
    if (finder >= 0) close(finder);
    if (listener >= 0) close(listener);
}

/* the screen stays on and the app keeps running for as long as it is open */
static void stay_awake(bool on)
{
    appletSetAutoSleepDisabled(on);
    appletSetMediaPlaybackState(on);
    appletSetFocusHandlingMode(on ? AppletFocusHandlingMode_NoSuspend : AppletFocusHandlingMode_SuspendHomeSleep);
}

/* 4-digit code, new on each launch. randomGet64() alone repeated on the console, so mix in csrng and the clock. */
static unsigned new_code(void)
{
    u64 v = randomGet64(), extra = 0;

    if (R_SUCCEEDED(csrngInitialize()))
    {
        if (R_SUCCEEDED(csrngGetRandomBytes(&extra, sizeof extra))) v ^= extra;
        csrngExit();
    }
    v ^= armGetSystemTick() * 0x9E3779B97F4A7C15ULL;
    v = (v ^ (v >> 30)) * 0xBF58476D1CE4E5B9ULL;
    v = (v ^ (v >> 27)) * 0x94D049BB133111EBULL;
    return (unsigned)((v ^ (v >> 31)) % 10000);
}

/* The app's sounds are the WAVs of pc/sounds, the same ones DropLink plays. Silent if audio cannot
 * be opened. The order is the one tools/gen_sounds.py writes. */
enum { SND_DONE, SND_ERROR, SND_TAB_FTP, SND_TAB_TRANSFER, SND_FTP_ON, SND_FTP_OFF, SND_EXIT,
       SND_FILE, SND_FTP_FILE, SND_FTP_DELETE, SND_FTP_RENAME, SND_COUNT };

static AudioOutBuffer buffers[SND_COUNT];
static bool audio_ready;

static void sound_make(AudioOutBuffer *out, const short *mono, int frames)
{
    size_t size = ((size_t)frames * 4 + 0xFFF) & ~(size_t)0xFFF; /* audout wants whole pages */
    s16 *pcm = memalign(0x1000, size);
    int i;

    if (!pcm) return;
    memset(pcm, 0, size);
    for (i = 0; i < frames; i++) pcm[2 * i] = pcm[2 * i + 1] = mono[i];
    armDCacheFlush(pcm, size);
    out->buffer = pcm;
    out->buffer_size = size;
    out->data_size = (size_t)frames * 4;
}

static void sound_open(void)
{
    int k;

    if (R_FAILED(audoutInitialize())) return;
    if (R_FAILED(audoutStartAudioOut())) { audoutExit(); return; }
    for (k = 0; k < SND_COUNT; k++) sound_make(&buffers[k], sound_data[k].pcm, sound_data[k].frames);
    audio_ready = true;
}

static void sound_play(int k)
{
    AudioOutBuffer *released = NULL;
    u32 count = 0;
    bool queued = false;

    if (!audio_ready || !buffers[k].buffer) return;
    audoutGetReleasedAudioOutBuffer(&released, &count);
    if (R_SUCCEEDED(audoutContainsAudioOutBuffer(&buffers[k], &queued)) && !queued) audoutAppendAudioOutBuffer(&buffers[k]);
}

static void sound_close(void)
{
    int k;

    if (!audio_ready) return;
    audoutStopAudioOut();
    audoutExit();
    for (k = 0; k < SND_COUNT; k++) free(buffers[k].buffer);
}

/* Grok Overlay NX2, only if it is installed: status.ini tells it what to show, comandos.ini brings
 * its buttons ("numero=N" and one "key=value"). A command already there at launch is ignored. */
#define OVL "sdmc:/config/grok-overlay"
#define OVL_DIR OVL "/apps/linkpc"

static int overlay_command(long long *seen, char *key, char *value)
{
    char line[64];
    long long number = 0;
    FILE *f = fopen(OVL_DIR "/comandos.ini", "r");

    if (!f) return 0;
    key[0] = value[0] = 0;
    while (fgets(line, sizeof line, f))
    {
        if (sscanf(line, "numero=%lld", &number) == 1) continue;
        sscanf(line, "%15[^=]=%15s", key, value);
    }
    fclose(f);
    if (number <= *seen) return 0;
    *seen = number;
    return key[0] != 0;
}

/* frames shown, for the FPS in the overlay */
static unsigned overlay_frames;

static void overlay_status(const char *ip, const char *code, bool ftp, bool awake)
{
    FILE *f;

    mkdir(OVL "/apps", 0777);
    mkdir(OVL_DIR, 0777);
    f = fopen(OVL_DIR "/status.ini", "w");
    if (!f) return;
    {
        static u64 last;
        static unsigned before;
        const u64 now = armGetSystemTick();
        const double secs = last ? (double)armTicksToNs(now - last) / 1e9 : 0;
        extern char *fake_heap_start; /* libnx: where the heap of this program begins */
        const size_t heap = (size_t)((char *)sbrk(0) - fake_heap_start);

        if (secs > 0) fprintf(f, "fps=%.0f\n", (overlay_frames - before) / secs);
        fprintf(f, "ram_mb=%.0f\n", (double)heap / 1048576.0);
        last = now;
        before = overlay_frames;
    }
    fprintf(f, "batimento=%lld\nsuporta=ftp,tela,novo_codigo\nip=%s\nporta=%d\ncodigo=%s\nftp=%d\ntela=%d\n",
            (long long)time(NULL), ip, FTP_PORT, code, ftp, awake);
    fclose(f);
}

int main(void)
{
    static uint32_t canvas[UI_W * UI_H];
    static ui_model model;
    static Thread thread;
    static Framebuffer fb;
    SocketInitConfig sockets = *socketGetDefaultInitConfig();
    char shown[64];
    PadState pad;
    bool net, nifm, threaded = false;
    double start = seconds(), measured = start;
    long long bytes = 0, ftp_bytes = 0;
    char ftp_address[64] = "";
    int tab = 0, finished = 0, arrived = 0, ftp_heard[3] = { 0, 0, 0 };
    double ticked = 0;

    padConfigureInput(1, HidNpadStyleSet_NpadStandard);
    padInitializeDefault(&pad);
    if (R_FAILED(framebufferCreate(&fb, nwindowGetDefault(), UI_W, UI_H, PIXEL_FORMAT_RGBA_8888, 2))) return 1;
    framebufferMakeLinear(&fb);

    /* larger buffers: the default ones limit the transfer speed */
    sockets.tcp_rx_buf_size = 0x40000;
    sockets.tcp_rx_buf_max_size = 0x100000;
    sockets.sb_efficiency = 4;
    sockets.num_bsd_sessions = 8; /* the transfer thread and each FTP client wait at the same time */
    net = R_SUCCEEDED(socketInitialize(&sockets)) || R_SUCCEEDED(socketInitializeDefault());
    nifm = R_SUCCEEDED(nifmInitialize(NifmServiceType_User));
    snprintf(pin, sizeof pin, "%04u", new_code());
    mkdir("sdmc:/GameNativePC-NX2", 0777);
    mkdir("sdmc:/GameNativePC-NX2/games", 0777);
    stay_awake(true);
    sound_open();
    if (net && nifm && R_SUCCEEDED(threadCreate(&thread, network, NULL, NULL, 0x20000, 0x2C, -2)))
    {
        if (R_SUCCEEDED(threadStart(&thread))) threaded = true;
        else threadClose(&thread);
    }

    struct stat info;
    bool overlay = stat(OVL, &info) == 0, awake = true;
    long long command = 0;
    double reported = -10;
    char key[16], value[16];

    if (overlay) overlay_command(&command, key, value);
    while (appletMainLoop())
    {
        u32 stride, y;
        u8 *out;

        u64 down;

        padUpdate(&pad);
        down = padGetButtonsDown(&pad);
        if (down & HidNpadButton_Plus)
        {
            sound_play(SND_EXIT);
            if (audio_ready) svcSleepThread(400000000); /* let it be heard */
            break;
        }
        if (down & HidNpadButton_R) { tab = 1; sound_play(SND_TAB_FTP); }
        if (down & HidNpadButton_L) { tab = 0; sound_play(SND_TAB_TRANSFER); }
        mutexLock(&lock);
        model.st = shared;
        snprintf(shown, sizeof shown, "%s", address);
        mutexUnlock(&lock);
        if (model.st.finished != finished)
        {
            finished = model.st.finished;
            arrived = model.st.arrived; /* no tick on top of the ding */
            sound_play(model.st.finished_bad ? SND_ERROR : SND_DONE);
        }
        else if (model.st.arrived != arrived && seconds() - ticked >= 0.3)
        {
            arrived = model.st.arrived;
            ticked = seconds();
            sound_play(SND_FILE);
        }
        if (!threaded) snprintf(model.st.message, sizeof model.st.message, "Não consegui abrir a rede");
        /* the FTP server keeps running when the other tab is on the screen */
        if (tab == 1 && (down & HidNpadButton_A) && net)
        {
            ftp_get(&model.ftp);
            model.ftp_failed = 0;
            if (model.ftp.on) ftp_stop();
            else if (ftp_start("sdmc:", pin, FTP_PORT)) snprintf(ftp_address, sizeof ftp_address, "%s", shown);
            else model.ftp_failed = 1;
            ftp_bytes = 0;
            ftp_get(&model.ftp);
            sound_play(model.ftp.on ? SND_FTP_ON : SND_FTP_OFF);
        }
        ftp_get(&model.ftp);
        if (overlay && seconds() - reported >= 1)
        {
            reported = seconds();
            if (overlay_command(&command, key, value))
            {
                bool on = value[0] == '1', restart = false;

                if (!strcmp(key, "tela")) stay_awake(awake = on);
                else if (!strcmp(key, "ftp") && on != model.ftp.on && net)
                {
                    model.ftp_failed = 0;
                    if (!on) ftp_stop();
                    else if (ftp_start("sdmc:", pin, FTP_PORT)) snprintf(ftp_address, sizeof ftp_address, "%s", shown);
                    else model.ftp_failed = 1;
                    ftp_bytes = 0;
                    ftp_get(&model.ftp);
                    sound_play(model.ftp.on ? SND_FTP_ON : SND_FTP_OFF);
                }
                else if (!strcmp(key, "novo_codigo"))
                {
                    restart = model.ftp.on;
                    if (restart) ftp_stop();
                    snprintf(pin, sizeof pin, "%04u", new_code());
                    if (restart) model.ftp_failed = !ftp_start("sdmc:", pin, FTP_PORT);
                    ftp_get(&model.ftp);
                }
            }
            overlay_status(shown, pin, model.ftp.on, awake);
        }
        /* a client received, deleted or renamed something: one sound, never a burst of them */
        {
            int now[3] = { model.ftp.received, model.ftp.deleted, model.ftp.renamed }, k;

            for (k = 0; k < 3; k++)
            {
                if (now[k] < ftp_heard[k]) ftp_heard[k] = now[k]; /* the server was opened again */
                if (now[k] == ftp_heard[k] || seconds() - ticked < 0.3) continue;
                ftp_heard[k] = now[k];
                ticked = seconds();
                sound_play(SND_FTP_FILE + k);
            }
        }
        /* a new address after the network comes back: the server is opened again */
        if (model.ftp.on && shown[0] && strcmp(shown, ftp_address))
        {
            ftp_stop();
            model.ftp_failed = !ftp_start("sdmc:", pin, FTP_PORT);
            snprintf(ftp_address, sizeof ftp_address, "%s", shown);
            ftp_get(&model.ftp);
            ftp_bytes = 0;
        }
        model.tab = tab;
        model.address = shown;
        model.pin = pin;
        model.t = seconds() - start;
        if (seconds() - measured >= 1)
        {
            model.speed = (double)(model.st.session - bytes) / (seconds() - measured) / 1048576.0;
            bytes = model.st.session;
            model.ftp_speed = (double)(model.ftp.bytes - ftp_bytes) / (seconds() - measured) / 1048576.0;
            if (model.ftp_speed < 0) model.ftp_speed = 0;
            ftp_bytes = model.ftp.bytes;
            measured = seconds();
        }
        ui_draw(canvas, &model);
        out = framebufferBegin(&fb, &stride);
        for (y = 0; y < UI_H; y++) memcpy(out + y * stride, canvas + y * UI_W, UI_W * 4);
        framebufferEnd(&fb);
        overlay_frames++;
        /* about 30 frames a second is enough, and leaves the processor to the transfer */
        svcSleepThread(16000000);
    }

    quit = true;
    ftp_stop();
    if (overlay) remove(OVL_DIR "/status.ini");
    if (threaded)
    {
        threadWaitForExit(&thread);
        threadClose(&thread);
    }
    sound_close();
    stay_awake(false);
    if (nifm) nifmExit();
    if (net) socketExit();
    framebufferClose(&fb);
    return 0;
}
