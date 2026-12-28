/*
 * Sección «Servidor de video».
 *
 * Elige por hogar (cuenta) por dónde pasa su video en vivo:
 * - Azure (VM de IA): video + análisis de IA, eventos y alertas automáticas.
 * - Oracle (esta VM): solo retransmisión en vivo, sin IA. Liviano, pero la
 *   VM es pequeña: el backend limita cuántos hogares pueden estar aquí.
 *
 * Va en su propio archivo para no tocar admin.js: agrega su enlace y su
 * sección al cargar y se registra en SECCIONES.
 */
(() => {
  const RTSP = 'rtsp://vigishield.app:8554/';
  const MODOS = { RtmpRelay: 'Cámara IP (relay)', MobileWebRtc: 'Celular', DirectRtsp: 'RTSP directo' };

  document.querySelector('nav.lateral .pie')?.insertAdjacentHTML('beforebegin',
    '<a href="#retransmision" data-seccion="retransmision">📡 Servidor de video</a>');
  document.querySelector('main')?.insertAdjacentHTML('beforeend', `
    <section data-seccion="retransmision" class="oculto">
      <h2>Servidor de video por cuenta</h2>
      <p class="sub"><b>Azure</b>: video con análisis de IA (necesita la VM de IA encendida).
        <b>Oracle</b>: solo video en vivo, sin IA ni alertas automáticas, por el servidor del backend. Pasa a Oracle
        solo las cuentas que necesites: la VM es pequeña y hay un máximo. El cambio se aplica en segundos; la app toma
        las direcciones nuevas al volver a abrir la cámara.</p>
      <div class="kpis" id="kpisRelay"></div>
      <p class="sub">Cámara IP: el relay de la casa debe empujar a <code>${RTSP}&lt;clave&gt;</code> (la app muestra el
        comando en la configuración de la cámara). Celular como cámara: no cambia nada, la app publica donde corresponde.</p>
      <div class="fila"><div class="crece"><label for="buscarRelay">Buscar</label><input id="buscarRelay" placeholder="Nombre o correo"></div>
        <div><label for="filtroRelay">Mostrar</label><select id="filtroRelay"><option value="todos">Todas</option>
          <option value="oracle">En Oracle</option><option value="azure">En Azure</option></select></div></div>
      <div class="tabla"><table><thead><tr><th>Servidor</th><th>Cuenta</th><th>Miembros</th><th>Cámaras</th><th></th></tr></thead>
        <tbody id="tablaRelay"></tbody></table></div>
    </section>`);

  const mb = (b) => `${(b / 1048576).toFixed(1)} MB`;
  let datos = null;

  function camaras(h) {
    if (!h.camaras.length) return '<span class="sub">Sin cámaras</span>';
    return h.camaras.map((c) => {
      const estado = h.servidor !== 'oracle' ? ''
        : c.enVivo ? chip(c.lectores ? `En vivo · ${c.lectores} viendo` : 'En vivo', 'ok') : chip('Sin transmitir', 'warn');
      const relay = h.servidor === 'oracle' && c.modo === 'RtmpRelay' && c.streamKey
        ? `<br><small>Relay: <code>${esc(RTSP + c.streamKey)}</code></small>` : '';
      const aviso = h.servidor === 'oracle' && c.modo === 'DirectRtsp'
        ? `<br><small>${chip('RTSP directo no sirve desde la nube', 'bad')}</small>` : '';
      return `${esc(c.nombre)} <small>(${esc(MODOS[c.modo] || c.modo)})</small> ${estado}${relay}${aviso}`;
    }).join('<br>');
  }

  function pintar() {
    if (!datos) return;
    const enVivo = datos.transmisiones.filter((t) => t.listo);
    $('#kpisRelay').innerHTML = [
      kpi(datos.habilitado ? 'Sí' : 'No', 'retransmisión Oracle activa'),
      kpi(`${datos.hogaresOracle} / ${datos.maxHogares}`, 'cuentas en Oracle (máx.)'),
      kpi(datos.servidorVideoResponde ? enVivo.length : '—', 'transmisiones en vivo'),
      kpi(datos.servidorVideoResponde ? enVivo.reduce((s, t) => s + t.lectores, 0) : '—', 'personas viendo'),
      kpi(datos.servidorVideoResponde ? mb(enVivo.reduce((s, t) => s + t.bytesEnviados, 0)) : 'sin respuesta', 'enviado (sesiones actuales)'),
    ].join('');
    const q = $('#buscarRelay').value.trim().toLowerCase();
    const f = $('#filtroRelay').value;
    const filas = datos.hogares.filter((h) => (f === 'todos' || h.servidor === f)
      && (!q || `${h.dueno} ${h.correo}`.toLowerCase().includes(q)));
    $('#tablaRelay').innerHTML = filas.length ? filas.map((h) => `<tr>
      <td>${h.servidor === 'oracle' ? chip('Oracle · sin IA', 'info') : chip('Azure · con IA')}
        ${h.habilitadaEn ? `<br><small>desde ${fechaLima(h.habilitadaEn)}</small>` : ''}</td>
      <td>${esc(h.dueno || '—')}<br><small>${esc(h.correo)}</small></td>
      <td>${h.miembros}</td>
      <td>${camaras(h)}</td>
      <td><button class="btn ${h.servidor === 'oracle' ? 'sec' : ''}" data-hogar="${esc(h.hogarId)}"
        data-a="${h.servidor === 'oracle' ? 'azure' : 'oracle'}">${h.servidor === 'oracle' ? 'Volver a Azure' : 'Pasar a Oracle'}</button></td>
    </tr>`).join('') : '<tr><td colspan="5" class="vacio">Sin cuentas.</td></tr>';
  }

  async function verRetransmision() {
    const cargar = async () => {
      try { datos = await json(`${API}/admin/retransmision`); pintar(); }
      catch (e) { $('#tablaRelay').innerHTML = `<tr><td colspan="5" class="vacio">No se pudo cargar: ${esc(e.message)}</td></tr>`; }
    };
    $('#buscarRelay').oninput = pintar;
    $('#filtroRelay').onchange = pintar;
    $('section[data-seccion="retransmision"]').onclick = async (e) => {
      const b = e.target.closest('button[data-hogar]');
      if (!b) return;
      const aOracle = b.dataset.a === 'oracle';
      if (!confirm(aOracle
        ? '¿Pasar esta cuenta a Oracle? Verá su video en vivo sin IA: no habrá eventos ni alertas automáticas.'
        : '¿Devolver esta cuenta a Azure? Su video dependerá de la VM de IA.')) return;
      b.disabled = true;
      try {
        datos = await json(`${API}/admin/retransmision/${b.dataset.hogar}`, { method: 'PUT', body: JSON.stringify({ servidor: b.dataset.a }) });
        pintar();
      } catch (err) { alert(`No se pudo: ${err.message}`); b.disabled = false; }
    };
    cada(15000, cargar);
  }

  SECCIONES.retransmision = verRetransmision;
  if (location.hash === '#retransmision') irA();
})();
