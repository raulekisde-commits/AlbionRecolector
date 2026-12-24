# Party, estimados y pestañas para la web Smogg

AlbionRecolector lee de forma pasiva los paquetes del juego (igual que StatisticsAnalysis) y escribe
**los mismos archivos que la copia Smogg SA**. Por defecto los guarda en una carpeta temporal
(`%TEMP%\AlbionRecolector`) y ahí deja solo lo que la web todavía no recibió por internet: las pestañas ya enviadas
se borran de `Vaults.json`, y cada estimado anota qué valor ya tiene la web (campos extra `SV`/`ST`, que la web y SA
ignoran). Al abrir el programa por primera vez con esta versión, se trae lo que había en `%USERPROFILE%\Smogg-SA` y
se manda lo que falte. Con `--carpeta %USERPROFILE%\Smogg-SA` se guarda todo como antes, para subirlo a mano en la web
(se usa una de las dos, Smogg SA o AlbionRecolector, no las dos a la vez, porque escriben los mismos archivos).

| Archivo | Qué tiene | Dónde lo usa la web |
|---|---|---|
| `Party.json` | La party y el equipo que se le vio a cada uno (arma, offhand, casco, pechera, botas, capa, montura) | CTA → **Cargar party del juego** (`cta.js`) |
| `EstimatedMarketValues.json` | El "Estimated Market Value" que manda el servidor con cada ítem, por calidad | Pestañas y recolector → Importar de StatisticsAnalysis → Automático (`sa-import.js`, `sa-watch.js`) |
| `Vaults.json` | Las pestañas del banco y del cofre de la guild, con lo que había en cada casillero al abrirla | Igual que el anterior: se compara con el stock de la pestaña de la web del mismo nombre |

## Diferencias con Smogg SA

- **La party se guarda sola** cada vez que cambia (entra o sale alguien, o se le ve el equipo a alguien).
  No hace falta el botón "Capturar party". Si la party se disuelve, `Party.json` se queda con la última
  (para poder cargarla en la CTA después).
- Todo se guarda a los pocos segundos (Smogg SA guardaba cada 2 minutos).
- Cada pestaña de `Vaults.json` trae `IsGuild` (true = cofre de la guild, false = banco). La web lo ignora.
- Una pestaña que no se pudo leer entera no se guarda ni se manda: queda la versión anterior y la consola pide volver a abrirla.
- El loot del CTA se copia en `LootPendiente.jsonl` (los últimos 3 días) para no perderlo si el programa se cierra.
- Cada pestaña de `Vaults.json` trae además `EstimatedSilver`: la suma de los estimados de lo que había al
  abrirla. La web no lo usa todavía; la consola lo muestra al abrir cada pestaña.
- No guarda `BlackMarketHistory.json` (no se pidió). La web sigue funcionando sin ese archivo.
- Al arrancar lee lo que ya había en la carpeta, para no perder lo que guardó Smogg SA.
- `Party.json` lleva `"by": "AlbionRecolector"` para saber qué programa lo escribió.

## Cómo se lee cada dato (códigos en `protocol-map.json`)

- **Party**: `PartyJoined` (lista de guids y nombres), `PartyPlayerJoined`, `PartyPlayerLeft`, `PartyDisbanded`.
  El equipo sale de `NewCharacter` (al ver a alguien cerca), `CharacterEquipmentChanged` y la respuesta de
  `GetCharacterEquipment` (al inspeccionar a alguien). **El equipo propio** el servidor no lo manda al entrar
  al mapa: aparece cuando te cambiás alguna pieza o te inspeccionás a vos mismo (igual que en StatisticsAnalysis). El número de ítem se traduce con `items.txt` de ao-bin-dumps.
- **Estimados**: cada `New*Item` trae el estimado por unidad en plata × 10000. Calidad: en `NewEquipmentItem`
  llega 1..5 (se guarda 0..4, como StatisticsAnalysis); el resto va sin calidad (-1).
- **Pestañas**: `BankVaultInfo` / `GuildVaultInfo` traen el lugar (en un banco de ciudad, `guid@número de mapa`; en un HO o una isla falta
  confirmar el formato, por eso se manda también el texto crudo, `Raw`) y la lista de pestañas;
  al abrir una llegan los ítems (`New*Item`, con id de objeto) y `AttachItemContainer` con el id de cada casillero.

## Uso

1. Instalar [Npcap](https://npcap.com) (lo mismo que pide StatisticsAnalysis).
2. Bajar el `.exe` de GitHub → Actions → última ejecución de **build** → Artifacts → `albion-recolector-win-x64`.
3. Abrirlo (como administrador si no ve paquetes) y jugar. `--adaptadores` lista las placas de red y
   `--adaptador N` elige una; `--carpeta DIR` guarda en otra carpeta; `--pcap archivo` lee una captura grabada.

## Enviar directo a la web por internet (opcional)

Además de guardar en la carpeta, el programa puede mandar datos a la web Smogg (Supabase), sin copiar archivos. Hay **dos niveles**:

| Nivel | Qué | Quién lo manda |
|---|---|---|
| **Público** | Estimados de ítems y party (con el equipo visto) | Cualquiera que ejecute el programa con el enlace público |
| **Restringido** | Pestañas del banco / cofre de la guild | Solo quien tenga una clave personal creada por staff en la web |

Cómo se usa:
1. En la web (Pestañas y recolector → Recolector en la nube) hay un **enlace público** (`SMGR1.…`, sin nada secreto). Se lo pasa a cualquiera.
   Staff además crea **claves personales** (una por persona, revocables); su enlace manda también las pestañas.
2. **No hace falta pasar nada para lo público:** el programa trae de fábrica el enlace público (`CloudConfig.DefaultPublicLink`), así que los estimados se mandan solos y la party también, pero solo mientras hay un CTA en curso en la web (desde que cierra la inscripción hasta que termina). Solo se usa `--nube` para cambiarlo, por ejemplo por un enlace con clave personal (pestañas del banco). En la PC, una vez: `AlbionRecolector.exe --nube "SMGR1.…"`. Se guarda en `%APPDATA%\AlbionRecolector\nube.json`; después alcanza con abrirlo.
   `--probar-nube` = manda una prueba y dice si la web la recibió (o por qué no); `--sin-publico` = no manda party ni estimados; `--sin-nube` = esa vez nada a internet; `--nube-quitar` = borra el enlace.
3. En la web: **Traer estimados ahora** (o automático cada 15 min), **Traer pestañas del banco…** y, en CTA, **Party del recolector (nube)**.

**Lo público no lleva tu cuenta.** Cada instalación genera un id y un secreto al azar (`%APPDATA%\AlbionRecolector\instalacion.json`). La web guarda solo
el hash del secreto: nadie puede escribir bajo el id de otra instalación, así que no se puede pisar la party ni los reportes de otra persona.
Lo que se manda de la party son los nombres y el equipo que ve el juego; lo leen solo las cuentas de la guild.

Cómo se cuidan las limitaciones:

| Limitación | Qué se hace |
|---|---|
| Que no llenen la base de basura (el envío público no tiene login) | Validación estricta de nombres, calidades, fechas y valores; 300 KB por envío; 30 envíos/min por instalación; altas nuevas: 5 por hora por IP (dato de mejor esfuerzo), 30 por minuto en total y 3000 instalaciones máximo (se borran las inactivas hace 14 días); 60 000 filas de estimados. |
| Que alguien falsee un precio | Por ítem y calidad se guardan los 5 reportes más nuevos de instalaciones distintas y la web usa la **mediana**. Una instalación no puede mover el valor. |
| Pestañas del banco | Solo con clave personal (hash en la base, revocable). La función rechaza party/estimados con esa clave y los públicos no pueden escribir pestañas. |
| Tamaño (`EstimatedMarketValues` ~440 KB) | Solo se manda un estimado nuevo o con otro valor (el mismo valor, recién a las 6 h, para refrescar la fecha); la primera vez, lotes de 1500 ítems (~100 KB). |
| Tamaño de las pestañas (`recolector_push` corta en 600 KB por envío) | Lotes de hasta 20 pestañas y ~300 KB. La web junta pestaña por pestaña. Una pestaña abierta de nuevo sin cambios no se repite (salvo pasada 1 h). |
| Pestañas que no interesan | Antes de mandar se pregunta qué pestañas se siguen (`recolector_track`, migración v44). Las demás van una sola vez y sin ítems (`Head`): nombre, lugar y si es personal. Los estimados de lo que se vio salen igual. Si agregan una en la web, a los 10 min como mucho se manda entera. |
| Cantidad de envíos | Party solo con un CTA en curso en la web (inscripción cerrada y sin terminar) y cada 5 s como mucho, pestañas cada 10 s, estimados cada 30 s, un lote cada 2 s. |
| Sin conexión / web ocupada | Reintento con espera creciente (5 s … 5 min), por separado para party, pestañas y estimados (si falla uno, los otros siguen). Lo pendiente se recalcula, no se pierde nada. El mismo error se muestra una vez; los repetidos, con `--detalle`. |
| Clave personal revocada | Se avisa una vez y dejan de mandarse las pestañas; la party y los estimados siguen. |

Nunca se modifica ni se reenvía nada del tráfico del juego. Al reiniciar el programa no se repite lo que la web ya tenía (queda anotado en la carpeta temporal).

Lado web (smogg-web-stock): `recolector_v2/migracion_recolector_v20.sql` (pestañas) y `migracion_recolector_v21.sql` (público) y `recolector-nube.js`.

## Energía sifonada (embotelladas)

`EnergiaSifonada.txt` en la carpeta, y **con clave personal de staff también va a la web** (`recolector_embo_push`, migración v42
de smogg-web-stock). El bot la toma de ahí y la carga al balance de embo; el encargo diario del bot pide solo la guild y los días
que nadie trajo.

- Qué se manda: las filas con guild de los últimos 9 días (`g` Smogg/Smogged, `t` fecha UTC, `p` jugador, `a` cantidad con signo), en
  lotes de 2000, y los **tramos vistos enteros** (`g`, `f` desde, `t` hasta). Una lectura del log son las respuestas que llegan seguidas
  (menos de 3 min entre una y otra) de la misma guild: como el log se abre en la página más nueva, el tramo va desde la fila más vieja
  de todas las páginas recorridas hasta el momento en que se abrió. Un día queda completo si un tramo lo cubre de 00:00 a 00:00 UTC.
  Para que el día de ayer cuente hay que abrir el log después de las 00:00 UTC y pasar las páginas hasta antes de ayer.
- Filas sin guild (el recolector se abrió después de entrar con el personaje y todavía no vio la guild) no se mandan.
- Sin clave personal no se manda nada (son datos de la guild). Si la web rechaza la clave, se dejan de mandar pestañas y energía.
- Se llena al abrir en el juego el **log de la cuenta de la guild** (ventana de la guild → pestaña de energía sifonada). Hay que ir
  pasando las páginas del log: cada página que el servidor manda se suma.
- Formato igual al log de Albion que ya carga el bot (`/eco embo cargar-dia`): tabulaciones, `"Date"` `"Player"` `"Reason"` `"Amount"`,
  fecha UTC `AAAA-MM-DD HH:MM:SS`, cantidad con signo (`Deposit` +, `Withdrawal` −), de la fila más vieja a la más nueva.
  El juego no manda el motivo: se deduce del signo.
- Sin repetidos: si abrís el log varias veces o recorrés páginas que se pisan, una fila (jugador + cantidad + segundo) entra una sola vez.
  El archivo acumula todo lo visto y al arrancar se vuelve a leer, así que reiniciar no duplica.
- Cómo se lee: la petición `GetGuildAccountLogs` dice qué pestaña se abrió (solo vale `constantes.pestanaEnergiaSifonada`) y la respuesta
  trae usuarios, cantidades (× 10000) y fechas (ticks .NET). Igual que StatisticsAnalysis (`GuildController.AddSiphonedEnergyEntries`).
- El log de 7 días llega por otra operación (`GetGuildAccountLogsLargeAmount`, 160 en el mapa, con los mismos parámetros que la de 24 hs; es una suposición hasta verla en el juego: con `--detalle` el programa muestra qué recibe y por qué lo ignora).
- Pendiente de comprobar en el juego: el código de la operación (159, sale de sumar el corrimiento de +4 que ya tienen las demás operaciones
  del mapa respecto del enum de SA) y que la pestaña de energía siga siendo la 2.

## Vincular con el login de Discord (tecla L o `--login`)

Sin abrir el cmd: la primera vez que se abre el .exe (si no existe `nube.json`) se abre sola la web para vincular, y con
el programa abierto la tecla **L** lo hace de nuevo. Al terminar, el envío a la web se vuelve a armar con el enlace nuevo
sin cerrar el programa (la captura sigue).

`AlbionRecolector.exe --login` abre la web Smogg con `?vincular=PUERTO&state=CÓDIGO`. La persona entra con Discord y toca «Vincular recolector». La web llama a `recolector_link_login` (migración v23 de smogg-web-stock): si la cuenta es staff crea una clave personal y la entrega; si es miembro sin permiso entrega el enlace público. La entrega es un POST a `http://127.0.0.1:PUERTO/cb` (el programa escucha solo en esa PC, con el código de un solo uso) y se guarda en `%APPDATA%\AlbionRecolector\nube.json`, igual que `--nube`. `--nube ENLACE` con clave manual sigue funcionando. `--web URL` cambia la dirección de la web.

## Loot y party del CTA

Con la nube activa (el enlace público de fábrica alcanza, no hace falta clave personal) el recolector también manda a la web
el loot del CTA que esté en curso (loot logger) y la party del CTA. Usa la misma identidad de instalación (`instalacion.json`)
y las funciones públicas de las migraciones v22 y v24 de smogg-web-stock.

- **Cuándo manda**: pregunta cada minuto si hay un CTA (`recolector_pub_cta_active`: inscripciones, en curso, o terminado hace
  menos de 2 h). El loot solo con el CTA en curso o terminado: cada 12 minutos y una última vez al terminar
  (`recolector_pub_cta_loot_push`, lotes de 500, idempotentes). La party cuando cambia (`recolector_pub_cta_party`), también
  durante las inscripciones. `--sin-nube` o `--sin-publico` lo apagan.
- **Cómo se lee**: evento `OtherGrabbedLoot` (278): de quién (1), quién lo agarró (2), plata (3, se ignora), ítem (4) y
  cantidad (5). La guild (8) y la alianza (51) salen de `NewCharacter` cuando se ve al jugador cerca; si todavía no se lo vio
  quedan vacías. El nombre en inglés sale de `items.txt`; la región es fija (`servidor.region` en `protocol-map.json`).
- **Límites**: el loot vive en memoria (si se cierra el programa en medio del CTA se pierde lo que no se mandó). El número de
  línea sale de la hora, así que una corrida nueva no pisa lo ya enviado.
