# Vesper Trade Copier

Add-on de NinjaTrader 8 que copia ejecuciones de una cuenta master a cuentas hijas.

## Instalación

1. Copiá `VesperTradeCopier.cs` a `Documents\NinjaTrader 8\bin\Custom\AddOns`.
2. Compilá con el NinjaScript Editor (F5).

## Cuentas

La lista de cuentas se arma al abrir la ventana o con el botón Refresh. Si conectás una cuenta nueva, apretá Refresh.

### Si una cuenta no aparece en el copier

Loguearse en NinjaTrader no alcanza. La cuenta del broker o prop firm (por ejemplo una conexión de Tradovate de TopOneFutures) tiene que estar agregada y conectada en Control Center > Accounts. Recién después, apretá Refresh en la ventana del copier.
