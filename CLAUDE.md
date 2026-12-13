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
- [ ] Qué datos leer (sugerido para Smogg: precios y órdenes del mercado). Cargarlos en `protocol-map.json`.
- [ ] Lenguaje: C#/.NET (igual que StatisticsAnalysisTool, Npcap con SharpPcap) o Go (igual que albiondata-client).
- [ ] Cómo se envían los datos a la web Smogg.
