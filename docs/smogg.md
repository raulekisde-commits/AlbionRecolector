# Party, estimados y pestañas para la web Smogg

AlbionRecolector lee de forma pasiva los paquetes del juego (igual que StatisticsAnalysis) y escribe
**los mismos archivos que la copia Smogg SA** en `%USERPROFILE%\Smogg-SA`. La web Smogg ya lee esa
carpeta, así que no hay que cambiar nada en la web: se usa una de las dos (Smogg SA o AlbionRecolector),
no las dos a la vez, porque escriben los mismos archivos.

| Archivo | Qué tiene | Dónde lo usa la web |
|---|---|---|
| `Party.json` | La party y el equipo que se le vio a cada uno (arma, offhand, casco, pechera, botas, capa, montura) | CTA → **Cargar party del juego** (`cta.js`) |
| `EstimatedMarketValues.json` | El "Estimated Market Value" que manda el servidor con cada ítem, por calidad | Cargar logs → Importar de StatisticsAnalysis → Automático (`sa-import.js`, `sa-watch.js`) |
| `Vaults.json` | Las pestañas del banco y del cofre de la guild, con lo que había en cada casillero al abrirla | Igual que el anterior: se compara con el stock de la pestaña de la web del mismo nombre |

## Diferencias con Smogg SA

- **La party se guarda sola** cada vez que cambia (entra o sale alguien, o se le ve el equipo a alguien).
  No hace falta el botón "Capturar party". Si la party se disuelve, `Party.json` se queda con la última
  (para poder cargarla en la CTA después).
- Todo se guarda a los pocos segundos (Smogg SA guardaba cada 2 minutos).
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
- **Pestañas**: `BankVaultInfo` / `GuildVaultInfo` traen el lugar (`guid@número de mapa`) y la lista de pestañas;
  al abrir una llegan los ítems (`New*Item`, con id de objeto) y `AttachItemContainer` con el id de cada casillero.

## Uso

1. Instalar [Npcap](https://npcap.com) (lo mismo que pide StatisticsAnalysis).
2. Bajar el `.exe` de GitHub → Actions → última ejecución de **build** → Artifacts → `albion-recolector-win-x64`.
3. Abrirlo (como administrador si no ve paquetes) y jugar. `--adaptadores` lista las placas de red y
   `--adaptador N` elige una; `--carpeta DIR` guarda en otra carpeta; `--pcap archivo` lee una captura grabada.

## Loot y party del CTA (subida directa a la web)

Además de los archivos, el recolector manda a la web Smogg el loot del CTA activo (loot logger) y la party.
No hace falta vincular cuenta: cada instalación genera su id y secreto (`%LOCALAPPDATA%\AlbionRecolector\install.json`).

- **Activar**: una sola vez `AlbionRecolector --supabase-url https://xxxx.supabase.co --supabase-clave CLAVE_PUBLICA`
  (queda en `%LOCALAPPDATA%\AlbionRecolector\smogg.json`; también sirven `SMOGG_SUPABASE_URL` / `SMOGG_SUPABASE_KEY`).
  Hace falta haber corrido en Supabase las migraciones v21, v22 y v24.
- **Cuándo manda**: pregunta cada minuto si hay un CTA (`recolector_pub_cta_active`: inscripciones, en curso, o
  terminado hace menos de 2 h). Loot solo con el CTA en curso o terminado: cada 12 minutos y una última vez al
  terminar (`recolector_pub_cta_loot_push`, lotes de 500, idempotentes). La party la manda cuando cambia
  (`recolector_pub_cta_party`), también durante las inscripciones.
- **Cómo se lee**: evento `OtherGrabbedLoot` (278): de quién (1), quién lo agarró (2), plata (3, se ignora),
  ítem (4) y cantidad (5). La guild (8) y la alianza (51) salen de `NewCharacter` cuando se ve al jugador cerca;
  si todavía no se lo vio quedan vacías. El nombre en inglés sale de `items.txt`; región fija (`servidor.region`).
- **Límites conocidos**: el loot vive en memoria (si se cierra el programa en medio del CTA se pierde lo que no se
  mandó todavía); el número de línea sale de la hora, así que una corrida nueva no pisa lo ya enviado.
