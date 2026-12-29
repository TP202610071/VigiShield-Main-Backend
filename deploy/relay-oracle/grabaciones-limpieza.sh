#!/bin/sh
# Red de seguridad del disco de grabaciones: MediaMTX ya borra lo de más de 14 días,
# pero si la cámara manda más bitrate del previsto el disco se llenaría antes.
# Si pasa del 90 %, borra los archivos más viejos (de cualquier cámara) hasta el 85 %.
DIR=/srv/grabaciones
mountpoint -q "$DIR" || exit 0
uso() { df --output=pcent "$DIR" | tail -1 | tr -dc '0-9'; }
[ "$(uso)" -lt 90 ] && exit 0
find "$DIR" -type f -name '*.mp4' -printf '%T@ %p\n' | sort -n | cut -d' ' -f2- |
while read -r f; do
  [ "$(uso)" -lt 85 ] && break
  rm -f -- "$f" && logger -t vigishield-grabaciones "disco lleno: borrado $f"
done
find "$DIR" -mindepth 1 -type d -empty -delete
