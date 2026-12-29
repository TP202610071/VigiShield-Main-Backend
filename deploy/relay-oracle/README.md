# Retransmisión en vivo sin IA (Oracle)

Permite ver las cámaras de algunos hogares **sin la VM de IA**: la misma VM del
backend recibe el video y lo reparte a la app (RTSP y HLS), sin detección.
Desde el panel (sección «📡 Servidor de video») o desde la app (Herramientas de
desarrollador → Servidor de video) se elige, por hogar, **Oracle** (solo video) o
**Azure** (video + IA). El código de la IA no se tocó: un hogar vuelve a la IA
con un clic.

## Cómo funciona

- Tabla `RetransmisionOracle`: una fila = ese hogar va por Oracle. Máximo
  `RelayOracle:MaxHogares` (3) para no saturar la VM (1 GB de RAM).
- `RelayOracle.Ajustar` cambia las URL de sus cámaras al armar el DTO:
  - `hlsViewUrl = https://vigishield.app/live/<clave>/index.m3u8`
  - `mediaMtxRtspUrl = rtsp://vigishield.app:8554/<clave>`
  - `servidorVideo = "oracle"`
- La app deriva todo del host de `hlsViewUrl` (`/ai/stream-token`,
  `/ai/en-vivo/<clave>`, `/ai/status/...`). nginx responde esas rutas en
  `vigishield.app`, así que **hasta las versiones viejas de la app ven el video**;
  las rutas de IA devuelven 404 «sin IA».
- La IA no recibe esas cámaras (`GetAllAiConfigAsync` las filtra).
- El teléfono como cámara (WHIP) publica al MediaMTX local en vez del de Azure.
- MediaMTX `vigishield-relay` (v1.23) con `authMethod: http` → backend
  `/api/relay/mediamtx-auth` (solo desde 127.0.0.1):
  - publicar: solo a claves de hogares en Oracle;
  - leer RTSP: con el token corto de `/ai/stream-token` como contraseña
    (`rtsp://viewer:<token>@vigishield.app:8554/<clave>`);
  - leer HLS: nginx pide permiso a `/api/relay/acceso-hls` con el JWT de la app
    (solo el dueño del hogar, sus miembros o un admin).

## Grabación 24/7

- Disco de bloque de 106 GB (el resto del cupo gratis de 200 GB) montado en
  `/srv/grabaciones` (`nofail` en fstab; si no monta, el video en vivo sigue y
  solo falla la grabación).
- MediaMTX graba cada transmisión tal cual llega (fMP4 de 1 h, escrito cada 1 s)
  y borra lo de más de 14 días (`recordDeleteAfter`). Si el disco pasa del 90 %,
  el temporizador `vigishield-grabaciones-limpieza` (cada 10 min) borra lo más
  viejo hasta el 85 %. Con la cámara de Diego (1080p, ~0,6 Mbps) son ~6 GB por día.
- Servidor de reproducción de MediaMTX en 127.0.0.1:9996:
  - `/grabaciones/video?path=&start=&duration=` → su `/get`, con `auth_request`
    a `/api/grabaciones/acceso` (JWT y cámara del hogar). No admite `Range`: la
    app vuelve a pedir el video desde la hora a la que se salta.
  - `/grabaciones/api/{camara}/lista` → tramos grabados (huecos de ≤ 3 s se unen).
  - `/grabaciones/api/{camara}/descargar?inicio=&fin=` → MP4 de hasta 2 h, armado
    con ffmpeg (video copiado, audio G.711→AAC para que la galería lo abra), una
    descarga a la vez.
- `GET /api/relay/perfil` → `{servidor, grabaciones, soloVideo}`: la app usa el
  modo simple (Cámara, Grabaciones, Ajustes) si el hogar va por Oracle y el
  usuario no es administrador.

Instalar: `grabaciones-limpieza.sh` en `/usr/local/bin/vigishield-grabaciones-limpieza`
y el `.service` y `.timer` en `/etc/systemd/system/` (`enable --now` el timer).
Requiere `ffmpeg` (`apt install --no-install-recommends ffmpeg`).

## Puertos

| Puerto | Qué | Abierto en |
|---|---|---|
| TCP 8554 | RTSP (publicar y leer) | lista de seguridad de OCI + iptables |
| TCP/UDP 8189 | ICE de WebRTC (teléfono como cámara) | lista de seguridad de OCI + iptables |
| 127.0.0.1:8888 | HLS (detrás de nginx en `/live/`) | solo local |
| 127.0.0.1:8889 | WebRTC/WHIP (detrás del backend) | solo local |
| 127.0.0.1:9998 | API de MediaMTX | solo local |
| 127.0.0.1:9996 | Grabaciones (detrás de nginx en `/grabaciones/`) | solo local |

En la VM no está `netfilter-persistent`: las reglas van directo en
`/etc/iptables/rules.v4` (antes del `REJECT`).

## Instalar

1. Binario: `mediamtx` v1.23 linux_arm64/amd64 en `/opt/vigishield-relay/`,
   junto con `mediamtx-relay.yml` (como `mediamtx.yml`).
2. Usuario `vigishield-relay` (sin shell) y `vigishield-relay.service` en
   `/etc/systemd/system/`; `systemctl enable --now vigishield-relay`.
3. `nginx-vigishield-relay.conf` en `/etc/nginx/snippets/vigishield-relay.conf`
   y `include /etc/nginx/snippets/vigishield-relay.conf;` dentro del `server`
   443 de `vigishield.app`. `nginx -t && systemctl reload nginx`.
4. Migración `AddRetransmisionOracle` (solo crea la tabla).
5. Puertos de la tabla de arriba.

## La cámara de casa

Una cámara `RtmpRelay` de un hogar en Oracle se publica a
`rtsp://vigishield.app:8554/<clave>` (antes `rtsp://api-ai.vigishield.app:8554/<clave>`).
El comando con ffmpeg aparece en la app, en la configuración de la cámara.
Una cámara `DirectRtsp` no sirve por Oracle (nadie la jala).

## Notas

- MediaMTX 1.23 sigue a cada lector de HLS con una sesión. nginx agrega
  `?cookieCheck=1` y quita las cookies para que la sesión vaya en la URL
  (`?session=...`), que sirve a cualquier reproductor. Sin eso: 302 y luego
  401 «session not found».
- `moq: false`: la 1.23 abre MoQ en 8892/8893 por defecto.
- El mosaico en vivo y las secciones de IA del panel no muestran las cámaras de Oracle.

## Revertir

- Un hogar: «Volver a Azure» en el panel o la app.
- Todo, sin desinstalar: `RelayOracle__Habilitado=false` en el env del backend y
  reiniciarlo (las cámaras vuelven a sus URL de Azure).
- Dejar de grabar: `record: false` en `/opt/vigishield-relay/mediamtx.yml` (MediaMTX
  lo recarga solo). El disco se suelta desde la consola de OCI tras `umount`.
- Desinstalar: `systemctl disable --now vigishield-relay`; quitar el `include`
  de nginx y recargar; quitar las 3 líneas de `/etc/iptables/rules.v4`.
