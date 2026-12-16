# Vesper Trade Copier

Add-on de NinjaTrader 8 que copia ejecuciones de una cuenta master a cuentas hijas.

## Instalación

1. Copiá `VesperTradeCopier.cs` a `Documents\NinjaTrader 8\bin\Custom\AddOns`.
2. Compilá con el NinjaScript Editor (F5).

## Cuentas

La lista de cuentas se arma al abrir la ventana o con el botón Refresh. Si conectás una cuenta nueva, apretá Refresh.

### Si una cuenta no aparece en el copier

Loguearse en NinjaTrader no alcanza. La cuenta del broker o prop firm (por ejemplo una conexión de Tradovate de TopOneFutures) tiene que estar agregada y conectada en Control Center > Accounts. Recién después, apretá Refresh en la ventana del copier.

## Versiones

- **v1**: versión original (tag `v1`).
- **v2**: arreglos.
  - Si se rechaza o queda en Unknown una pata de protección del follower, reintenta una vez y, si falla, cierra el follower a mercado con aviso en la ventana.
  - Si el follower sale por su propio target o stop, ajusta la protección en vez de recrearla.
  - Antes de cualquier salida lee la posición real del follower y nunca sale por más (margen de 3 s tras cada ejecución).

v2 todavía no está compilada ni probada en Sim.
