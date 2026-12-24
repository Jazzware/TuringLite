# TuringLite - reglas de trabajo

## Ramas y versiones
Convención completa: `GitHub/cerebro/shared/branching.md` (decisión 0002). Aplica a todos los repos de `GitHub/`.
- `main`: lo terminado, candidato a la próxima versión. `work/<ticket>-<tema>`: cambios cortos desde `main`; vuelven con PR revisado por la otra persona.
- `release/X.Y`: versión congelada; solo arreglos vía `release-work/X.Y/<ticket>-<tema>`. Se fusiona a `production`, se etiqueta `vX.Y.0` y se regresa a `main`.
- `production`: lo publicado. `hotfix/X.Y.Z`: urgencia desde `production`; el arreglo también va a `main` y a la `release/*` abierta.
- Nada de push directo a `main`, `release/*` ni `production`: solo PR. Versiones `X.Y.Z`: Z arreglos, Y funciones, X cambios grandes.

**Estado (2026-12-24):** las versiones se publican al subir una etiqueta `vX.Y.Z` (workflow `release.yml`), no por rama; fusionar a `main` no publica. La rama `production` aún no existe: hasta que se cree, la etiqueta se pone sobre el commit de `main` que se quiere publicar (_TODO_ del dueño: mover las etiquetas a `production`).
