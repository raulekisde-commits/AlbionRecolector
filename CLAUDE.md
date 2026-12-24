# CLAUDE.md — contexto del proyecto

## Qué es
App propia que lee **de forma pasiva** el tráfico de red de Albion Online y extrae los mismos datos que leen:
- **albiondata-client** (ao-data, Go): https://github.com/ao-data/albiondata-client
- **AlbionOnline-StatisticsAnalysis** (Triky313, C#/.NET, GPL-3.0): https://github.com/Triky313/AlbionOnline-StatisticsAnalysis

Se usa junto con la web Smogg (smogg-web-stock).

## Reglas que no se rompen
1. **Solo lectura pasiva.** Nunca modificar, inyectar, reenviar ni bloquear paquetes. Lo mismo que hace el Albion Data Project.
2. **Licencias.** StatisticsAnalysisTool es GPL-3.0: si se copia su código literal, esta app tiene que ser GPL. Copiar **los códigos, las claves de parámetros y el formato**, y reescribir el código. Revisar la licencia de albiondata-client antes de copiar código literal de ahí.
3. **No hay números sueltos en el código.** Todo lo que cambia con un parche (códigos de evento/operación, claves de parámetros, versión de Photon) vive en `protocol-map.json`.

## Dónde está la lectura de paquetes en los repos de referencia
Clonarlos en `upstream/` con `scripts/clone-upstream.ps1` (Windows) o `scripts/clone-upstream.sh`. Esa carpeta está en `.gitignore`.

**StatisticsAnalysisTool** (`upstream/StatisticsAnalysis/src/`):
- `StatisticsAnalysisTool.PhotonPackageParser/`: `PhotonParser.cs` (~16 KB, el núcleo), `PhotonPacketFramer.cs`, `PhotonFragmentAssembly.cs`
- `StatisticsAnalysisTool.Protocol18/Photon/`: deserializador. Albion usa Photon Protocol 18.
- `StatisticsAnalysisTool.Network/`: `AlbionParser.cs`, `HandlersCollection.cs`, handlers de Event/Request/Response
- Enums de códigos: `grep -rl "enum EventCodes\|enum OperationCodes"`
- Captura: socket (requiere administrador) o Npcap (permite filtrar IP y puerto, sirve con VPN)

**albiondata-client** (`upstream/albiondata-client/`):
- `CLAUDE.md` de la raíz: leerlo primero
- `client/`: archivos `operation_*.go` / `event_*.go` y los códigos
- `lib/`, `thirdparty/`: decodificador Photon

**No leer:** UI, traducciones, imágenes, `GameFileData`, `frontend/`. No sirven y gastan tokens.

## Cómo trabajar ahorrando uso (plan Pro)
- Leer **solo los archivos de red** listados arriba, nunca explorar el repo entero (~500k+ tokens).
- Leer solo los handlers de los datos que estén en `protocol-map.json`.
- Abrir **un chat o sesión nueva por tarea**: analizar repos, implementar un dato, actualizar después de un parche. Cada mensaje relee toda la conversación.
- Usar **Sonnet** para leer código y actualizaciones de rutina. **Opus** solo para lo difícil (cambios en el parser Photon).
- Medir: anotar el % de Configuración → Uso antes y después de cada tarea.

Costos aproximados de referencia:
| Tarea | Tokens aprox. |
|---|---|
| Entender la lectura de paquetes (ambos repos, solo red) | 40–80k |
| Implementar 3–5 datos | 100–200k |
| Actualizar después de un parche (solo diffs, con la skill) | 15–50k |

## Después de un parche de Albion
Usar la skill `albion-sync-protocolo-red` (`.claude/skills/`). Lee `protocol-map.json`, saca el diff de los archivos de red de cada repo desde `synced_with`, actualiza los códigos y avisa qué quedó roto.

## Pendiente de decidir
- [x] Datos: party (con equipo), estimados de ítems y pestañas del banco / cofre de la guild (portados de SA). Pendiente sugerido: precios y órdenes del mercado.
- [x] Lenguaje: C#/.NET 8 con Npcap (SharpPcap). Código en `src/AlbionRecolector/`, pruebas en `tests/`.
- [x] Envío a la web: por internet (`Cloud/`). En disco, carpeta temporal `%TEMP%\AlbionRecolector` solo con lo pendiente; `--carpeta` guarda todo con el formato de la copia Smogg SA (ver `docs/smogg.md`).

## Mapa del código
- `Photon/`: `PhotonPacketParser` (paquete, comandos, fragmentos) y `Protocol18Reader` (deserializador). Escritos de cero.
- `Protocol/`: `ProtocolMap` (lee `protocol-map.json`; el código pide eventos por nombre) y `Params` (lectura tolerante de parámetros).
- `Albion/`: `AlbionDispatcher` (código 252/253 → lector), `PartyTracker`, `GuildTracker` (conectados de la guild: lista al entrar + cambios), `ItemTracker` (estimados), `VaultTracker` (pestañas), `GameData` (items.txt / world.txt de ao-bin-dumps).
- `Export/`: `SmoggFolder` (formato de los JSON) y `SmoggExporter` (guarda lo que cambió cada 3 s).
- `Cloud/`: `CloudConfig` (enlace SMGR1.), `CloudSender` (POST a `recolector_push` de Supabase) y `CloudExporter` (solo lo que la web no tiene, lotes de pestañas ≤20 y ~300 KB, reintentos por tipo). Ver `docs/smogg.md`.
- `Capture/`: `PcapCapture` (Npcap, solo escucha) y `UdpExtractor`.

## Ramas y versiones
- La rama real es **`main`**. La rama por defecto de GitHub apunta a `claude/project-thread-p3y6z6` (vieja): siempre
  partir de `origin/main` y abrir los PR contra `main`.
- Los `.exe` salen de GitHub Actions (`build.yml`, `release.yml`). No repartir binarios armados fuera de ahí: si no, el
  código de lo que corre la gente no queda en git (pasó con la versión "loot WB").

## Contratos con la web
- RPC que usa hoy: `recolector_pub_push`, `recolector_push`, `recolector_track` (qué pestañas se siguen, clave personal, migración v44), `recolector_pub_cta_active`, `recolector_pub_cta_party`,
  `recolector_pub_cta_loot_push`, `recolector_pub_cta_presence_push` (conectados durante el CTA, migración v34), `recolector_embo_push` (energía sifonada, clave personal, migración v42). Firmas en `API-CONTRACTS.md` del ecosistema. Las dos `*_cta_active/party` no tienen
  migración en `smogg-web-stock`: leer su definición en la base antes de cambiar lo que se manda.
- Archivos de la carpeta (temporal o `--carpeta`): mismo formato que `smogg-sa`; no cambiar campos existentes, solo agregar.
- `protocol-map.json` va como recurso dentro del .exe (`ProtocolMap.LoadEmbedded`) y es el que se usa siempre;
  otro, solo con `--protocol-map archivo`.

- Cada envío lleva la cabecera `x-recolector-version`.
- Party, loot y conectados del CTA van por separado (`CtaSync`): si la web rechaza uno (error o `reason`), los otros siguen.
  El loot se copia en disco (`Export/LootFile`, `LootPendiente.jsonl`, 3 días) hasta que la web lo recibe.

## Conectados de la guild y embo
- La lista de miembros llega UNA vez, al entrar con el personaje (GuildInfo largo, código 103); tocar G no la pide de nuevo.
  Hay que abrir el recolector antes de entrar. Cambios: GuildMemberUpdated (104). `--volcar-guild` guarda mensajes
  candidatos en `%USERPROFILE%\Smogg-SA\VolcadoGuild.txt` para investigar formatos.
- Hay dos guilds (Smogg y Smogged): cada fila de `EnergiaSifonada.txt` lleva la columna `Guild` y la guild es parte de la clave.
- La energía va a la web (kind `embo`, `CloudExporter`) con filas y tramos vistos enteros (`SiphonedTracker.PendingWindows`): ver `docs/smogg.md`.

## Pruebas
- `dotnet test AlbionRecolector.sln -c Release` (.NET 8 SDK; si no está instalado, correr el workflow `build`).
- `tests/captures/` está vacía: cuando haya capturas `.pcap` de referencia, cada cambio de `protocol-map.json` o de
  `Photon/` se prueba con `--pcap` offline además de las pruebas sintéticas. Ver la skill `albion-packet-analyzer`.
- La skill `albion-sync-protocolo-red` está en `skill-pendiente/`, no en `.claude/skills/` (el README dice lo contrario).
