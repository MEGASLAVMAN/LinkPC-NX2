# LinkPC NX2 + DropLink

Companion tools for [GameNativePC NX2](https://github.com/MEGASLAVMAN/GameNativePC-NX2): **DropLink** sends a game folder from the PC,
**LinkPC** receives it on the Nintendo Switch 2 (homebrew, libounce), straight over the local network. By MEGASLAVMAN.

## Português

São o complemento do GameNativePC NX2: o **LinkPC** (NRO) recebe os jogos no Switch e o **DropLink** (`.exe`) envia do PC, sem servidor no meio.

### Como usar

1. Baixe `LinkPC.nro` e `DropLink.exe` da [mesma release](https://github.com/MEGASLAVMAN/LinkPC-NX2/releases).
2. Copie o `LinkPC.nro` para `/switch/` no cartão e abra pelo hbmenu. A tela mostra o IP e um código de 4 números.
3. No PC, abra o `DropLink.exe`, arraste a pasta do jogo, digite o código e clique em **Enviar**. Os jogos chegam em `/GameNativePC-NX2/games/`.

No LinkPC, **R** abre a aba **FTP** e **L** volta. **A** liga e desliga o servidor (porta 1337, usuário `linkpc`, senha = o código da tela, modo passivo). **+** sai.

- A conexão começa conferindo código, versão, espaço livre e a lista de arquivos.
- Cada bloco de 4 MB é conferido por SHA-256; se a rede cair, o envio continua de onde parou.
- Com o LinkPC aberto a tela não apaga nem escurece. O botão POWER não pode ser bloqueado.
- Só para rede local: nada é criptografado. O FTP dá acesso ao cartão inteiro, por isso começa desligado. 5 códigos errados bloqueiam.

## English

Drop a game folder on DropLink, type the code shown by LinkPC and press Enviar. Transfers use SHA-256 checked 4 MB blocks and resume after drops.
LinkPC also has an FTP server for the SD card (R tab, off until you press A). Local network only; traffic is not encrypted.

## Folders and build

- `switch/`: LinkPC. devkitPro with libounce, then `make`.
- `pc/`: DropLink. Run `build.bat` (C# compiler that ships with Windows).
- `tests/` (Linux, from the repository root): `python3 tests/test.py` and `python3 tests/test_drop.py` (need mono);
  for FTP, `cc -o /tmp/ftpd tests/test_ftp.c switch/source/ftp.c -lpthread && python3 tests/test_ftp.py`.
- `tools/`: font generator and screen preview. The screen font is pre-rendered from DejaVu Sans Bold (`licenses/DejaVu.txt`).

## License

MIT (`LICENSE`). The screen font comes from DejaVu and keeps its own license (`licenses/DejaVu.txt`).
