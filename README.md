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
src/                      Código de la app (lenguaje a decidir)
tests/captures/           Paquetes grabados para probar el parser
```

## Primeros pasos
1. `scripts/clone-upstream.ps1` (Windows) o `scripts/clone-upstream.sh`
2. Elegir los datos a leer y cargarlos en `protocol-map.json`
3. Elegir el lenguaje y empezar en `src/`

## Reglas
Solo lectura pasiva de tráfico: nunca modificar ni inyectar paquetes. Ver `CLAUDE.md`.
