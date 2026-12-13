---
name: albion-sync-protocolo-red
description: Usar después de un parche de Albion Online para actualizar cómo esta app lee los paquetes de red, copiando los cambios de albiondata-client y StatisticsAnalysisTool.
---

# Sincronizar la lectura de paquetes de Albion después de un parche

Objetivo: que esta app siga leyendo los mismos datos que **albiondata-client** (ao-data, Go) y **AlbionOnline-StatisticsAnalysis** (Triky313, C#/.NET) cuando Albion cambia códigos o parámetros en un parche. Gastar pocos tokens: leer **solo diffs** y **solo archivos de red**, nunca el repo entero.

## Reglas fijas
- La app es **solo lectura pasiva** de tráfico. Nunca modificar, inyectar ni reenviar paquetes.
- StatisticsAnalysisTool es GPL-3.0: copiar **números y formato** (códigos, claves de parámetros, tipos) y reescribir el código. No pegar código literal.
- No leer UI, traducciones, imágenes, `GameFileData` ni `frontend/`.

## Archivos que importan
**StatisticsAnalysisTool** (`upstream/StatisticsAnalysis/src/`):
- `StatisticsAnalysisTool.PhotonPackageParser/`: `PhotonParser.cs`, `PhotonPacketFramer.cs`, `PhotonFragmentAssembly.cs`
- `StatisticsAnalysisTool.Protocol18/Photon/`: deserializador Photon Protocol 18
- `StatisticsAnalysisTool.Network/`: `AlbionParser.cs`, `HandlersCollection.cs`, handlers
- Enums de códigos: `grep -rl "enum EventCodes\|enum OperationCodes"`
- Solo los handlers de los datos que están en `protocol-map.json`

**albiondata-client** (`upstream/albiondata-client/`):
- `CLAUDE.md` de la raíz (corto, leer primero)
- `client/`: `operation_*.go` / `event_*.go` de los datos usados y la definición de códigos
- `lib/`, `thirdparty/`: solo si cambió el decodificador Photon

## Pasos
1. Leer `protocol-map.json`: anotar los commits de `synced_with` y la lista de `datos`.
2. Correr `scripts/clone-upstream.sh` (o `.ps1` en Windows) para traer lo último de los dos repos. Si un repo sigue en el mismo commit que `synced_with`, saltarlo.
3. Diff **solo de los archivos de red**:
   `git -C upstream/<repo> diff <viejo> HEAD -- <rutas de arriba>`
   Sin git local: la vista compare de GitHub `.../compare/<viejo>...<nuevo>`, leyendo solo esos archivos.
   Si `synced_with` está en `null` (primera vez), no hay diff: leer los archivos de red de los datos elegidos y llenar `protocol-map.json`.
4. Clasificar cada cambio:
   - **Renumeración de códigos** (enum corrido): actualizar `codigo` en `protocol-map.json`.
   - **Claves de parámetros cambiadas** en un handler usado: actualizar `params`.
   - **Cambio en framing/deserializador Photon**: portar la lógica al parser de `src/`. Es lo más delicado.
   - **Datos nuevos o cifrados**: avisar; puede que ese dato ya no se pueda leer.
   - Handlers que la app no usa: ignorar.
5. Si los dos repos difieren para el mismo dato, preferir el de commit más reciente posterior al parche y avisarlo.
6. Aplicar cambios, actualizar `synced_with` y `synced_at`, correr las pruebas con `tests/captures/` si hay capturas.
7. Agregar una fila a `docs/parches.md`.
8. Informar al usuario: qué cambió, qué datos se actualizaron, cuáles quedaron rotos o sin confirmar, y que pruebe con el juego abierto.

## Si los repos todavía no se actualizaron
Si ninguno tiene commits posteriores a la fecha del parche, no adivinar códigos: decir que hay que esperar o capturar tráfico y comparar a mano.
