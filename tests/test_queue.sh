#!/bin/sh
# needs cc, mono/mcs and xvfb-run; uses port 8766
cd "$(dirname "$0")/.." && t=$(mktemp -d) && mkdir $t/sd || exit 1
cc -Wall -o $t/srv tests/test_server.c switch/source/server.c switch/source/sha.c || exit 1
res=$(for f in pc/sounds/*.wav; do printf -- "-resource:%s,%s " $f ${f##*/}; done)
mcs -langversion:5 -out:$t/t.exe -main:T $res -r:System.Windows.Forms.dll -r:System.Drawing.dll pc/DropLink.cs tests/TestQueue.cs || exit 1
$t/srv $t/sd/ 8766 $t/sd/wine/games.txt & P=$!; sleep 0.5
HOME=$t timeout 200 xvfb-run -a -s "-screen 0 1280x1024x24" mono $t/t.exe $t $t/sd; R=$?
kill $P; rm -r $t; exit $R
