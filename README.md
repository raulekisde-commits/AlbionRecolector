# albion-sniffer

Lector pasivo de paquetes de red de Albion Online para alimentar la web Smogg.
Toma como referencia albiondata-client y AlbionOnline-StatisticsAnalysis.

## Estructura
```
CLAUDE.md                 Contexto, reglas y recomendaciones (lo lee Claude Code)
protocol-map.json         Todo lo que cambia con los parches: códigos, parámetros, versión
.claude/skills/           Skill para actualizar después de un parche
docs/                     Notas del protocolo y bitácora de parches
scripts/clone-upstream.*  Clona los repos de referencia en upstream/ (no se versiona)
src/AlbionRecolector/     Código de la app (C# / .NET 8, captura con Npcap vía SharpPcap)
tests/                    Pruebas (dotnet test) y paquetes grabados en tests/captures/
```

## Qué lee hoy
Party (con el equipo de cada uno), estimados de los ítems y pestañas del banco / cofre de la guild.
Los manda a la web Smogg por internet y guarda en una carpeta temporal (`%TEMP%\AlbionRecolector`) solo lo que
la web todavía no recibió. Con `--carpeta %USERPROFILE%\Smogg-SA` guarda todo como antes (mismo formato que la copia
Smogg SA, para subirlo a mano). Detalle en [`docs/smogg.md`](docs/smogg.md).

El Release arma un solo `AlbionRecolector.exe` (no necesita .NET ni otro archivo; sí Npcap): se abre con doble clic.
La ventana se llama «Recolector de Smogg». La primera vez abre sola la web para vincular con Discord, y con el programa
abierto la tecla **L** vuelve a vincular (lo mismo que `--login`). `protocol-map.json` va adentro del .exe y es el que se
usa siempre; para probar con otro: `--protocol-map archivo`.

**Actualizar:** al abrir avisa si hay un Release más nuevo; la tecla **U** (o `--actualizar`) baja el `AlbionRecolector.exe`
del último Release, comprueba tamaño y SHA-256, reemplaza el mismo archivo (misma carpeta y nombre) y lo vuelve a abrir.
Necesita que el repo sea público (si no, GitHub no deja bajar los Releases sin cuenta).

## Compilar y probar
```
dotnet test
dotnet run --project src/AlbionRecolector -- --ayuda
```
El `.exe` para Windows lo arma GitHub Actions (workflow `build`; el workflow `release` lo adjunta solo, sin zip, al Release).

## Reglas
Solo lectura pasiva de tráfico: nunca modificar ni inyectar paquetes. Ver `CLAUDE.md`.

## Con ExitLag u otra VPN de juegos

El recolector escucha todos los adaptadores que no son loopback (incluidos los virtuales de ExitLag/TAP/Wintun), con o sin IP, y descarta el paquete duplicado si se ve en dos adaptadores a la vez. Solo escucha, nunca envía ni modifica nada.
Si no llega nada: abrí ExitLag y el juego antes que el programa, y si sigue igual corré `AlbionRecolector --diagnostico` (cuenta los puertos UDP por adaptador) y mandá la salida. `--puertos 5055,5056` cambia los puertos a escuchar.
