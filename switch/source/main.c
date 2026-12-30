/* LinkPC NX2 - Switch 2 app: shows the address and the code, and receives games from the PC.
 * The network runs on its own thread; the main thread draws. */
#include <arpa/inet.h>
#include <poll.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <unistd.h>
#include <switch.h>
#include "ftp.h"
#include "server.h"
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
    lk_config cfg = { ROOT, pin, tick, NULL };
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
    int tab = 0;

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
    if (net && nifm && R_SUCCEEDED(threadCreate(&thread, network, NULL, NULL, 0x20000, 0x2C, -2)))
    {
        if (R_SUCCEEDED(threadStart(&thread))) threaded = true;
        else threadClose(&thread);
    }

    while (appletMainLoop())
    {
        u32 stride, y;
        u8 *out;

        u64 down;

        padUpdate(&pad);
        down = padGetButtonsDown(&pad);
        if (down & HidNpadButton_Plus) break;
        if (down & HidNpadButton_R) tab = 1;
        if (down & HidNpadButton_L) tab = 0;
        mutexLock(&lock);
        model.st = shared;
        snprintf(shown, sizeof shown, "%s", address);
        mutexUnlock(&lock);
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
        }
        ftp_get(&model.ftp);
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
        /* about 30 frames a second is enough, and leaves the processor to the transfer */
        svcSleepThread(16000000);
    }

    quit = true;
    ftp_stop();
    if (threaded)
    {
        threadWaitForExit(&thread);
        threadClose(&thread);
    }
    stay_awake(false);
    if (nifm) nifmExit();
    if (net) socketExit();
    framebufferClose(&fb);
    return 0;
}
