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

## Enviar directo a la web por internet (opcional)

Además de guardar en la carpeta, el programa puede mandar los mismos datos a la web Smogg (Supabase), sin copiar archivos.

1. La web (staff): **Cargar logs → Recolector en la nube → Crear clave** para cada persona. Sale un enlace `SMGR1.…` una sola vez.
2. En la PC de esa persona, una vez: `AlbionRecolector.exe --nube "SMGR1.…"`. Se guarda en `%APPDATA%\AlbionRecolector\nube.json`; después alcanza con abrirlo.
   `--sin-nube` = esa vez no manda nada; `--nube-quitar` = borra el enlace.
3. En la web: **Traer estimados ahora** (o automático cada 15 min), **Traer pestañas del banco…** y, en CTA, **Party del recolector (nube)**.

Cómo se cuidan las limitaciones:

| Limitación | Qué se hace |
|---|---|
| Que nadie más mande datos | Clave personal (48 hex) dentro del enlace; en la base solo está su hash; la staff la revoca desde la web. La función solo escribe en `recolector_data`. |
| Tamaño (`EstimatedMarketValues` ~440 KB) | Solo se manda lo que cambió desde lo último que la web aceptó; la primera vez, lotes de 1500 ítems (~100 KB). Tope de 600 KB por envío en la base. |
| Cantidad de envíos | Party cada 5 s como mucho, pestañas cada 10 s, estimados cada 30 s, un lote cada 2 s; la base corta en 30 por minuto por clave. |
| Sin conexión / web ocupada | Reintento con espera creciente (5 s … 5 min). Lo pendiente se recalcula, no se pierde nada. |
| Clave inválida o revocada | Se avisa una vez y no se sigue mandando hasta tener un enlace nuevo. |
| Pestañas y estimados viejos | La base junta por fecha: nunca pisa un dato nuevo con uno viejo. |

Solo se manda lo mismo que ya iba a los archivos (party con equipo, estimados, pestañas del banco); nunca se modifica ni se reenvía nada del tráfico del juego.
Al reiniciar el programa vuelve a mandar todo una vez (la base ignora lo que ya tiene más nuevo).

Lado web: `recolector_v2/migracion_recolector_v20.sql` y `recolector-nube.js` en smogg-web-stock.
