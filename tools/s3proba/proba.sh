#!/bin/sh
# WStation S3 mérés – a DSM Feladatütemezőjéből, sima felhasználóként: sh /volume1/WStation/s3/proba.sh
# Generált adattal mér, a mellette lévő „munka” mappában (kb. 400 MB szabad hely kell), a végén törli. Az eredmény: eredmeny_s3.txt
D="$(cd "$(dirname "$0")" && pwd)"
cd "$D" || exit 1
export TMPDIR="$D" HOME="$D"
P="$D/program/s3proba"; M="$D/munka_s3proba"; E="$D/eredmeny_s3.txt"
chmod +x "$P" 2>/dev/null

{
  echo "=== WStation S3 mérés ==="; date; uname -a
  grep -E "productversion|buildnumber" /etc.defaults/VERSION 2>/dev/null
  free -m 2>/dev/null; df -h "$D" 2>/dev/null
  SZABAD=$(df -Pk "$D" | awk 'NR==2 {print $4}')
  if [ "$SZABAD" -lt 512000 ]; then echo "Kevés a szabad hely (legalább 500 MB kell), a mérés elmaradt."; echo "=== vége ==="; exit 0; fi
  for EV in 3 5; do
    rm -rf "$M"
    # betolt: CSV-ből / gyorsítótárból / hozzáfűzés után csak az új rész / újraírás után teljes
    for L in general index betolt betolt hozzafuz betolt ujrairas betolt; do "$P" $L $EV "$M" 2>&1; done
  done
  rm -rf "$M"
  free -m 2>/dev/null; date
  echo "=== vége ==="
} > "$E" 2>&1
