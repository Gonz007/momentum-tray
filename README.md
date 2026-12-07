# Momentum Tray

Control de escritorio en español para los Sennheiser MOMENTUM 4 en Windows 11 de 64 bits. Se abre junto al reloj y sigue el modo claro u oscuro de la barra de tareas. Los botones seleccionados usan el color de énfasis de Windows y se actualizan mientras la aplicación está abierta. La parte inferior del panel muestra la conexión Bluetooth y la batería.

| Modo oscuro | Modo claro |
| --- | --- |
| ![Panel oscuro con énfasis verde azulado](assets/vista-oscura.png) | ![Panel claro con énfasis azul](assets/vista-clara.png) |

## Uso

Descarga el ejecutable portátil desde [Releases](https://github.com/Gonz007/momentum-tray/releases/latest). Haz clic en los audífonos de la bandeja de Windows para abrir el panel. Si el icono aparece bajo la flecha `^`, puedes arrastrarlo junto al reloj. Cerrar el panel deja la app en la bandeja. Para salir, haz clic derecho en el icono y elige **Salir de Momentum Tray**.

Al detectar los audífonos, la app lee las cuatro pestañas en segundo plano. Los datos disponibles aparecen al abrir el panel o cambiar de pestaña y se actualizan por Bluetooth. Al reabrir el panel, el modo y el porcentaje de Ambiente esperan una lectura nueva para reflejar los cambios hechos con los controles táctiles de los audífonos.

| Pestaña | Controles |
| --- | --- |
| Ambiente | Cancelación de ruido, transparencia, modo adaptativo, apagado del control de ruido, reducción de viento y pausa en transparencia máxima. |
| Sonido | Ecualizador de cinco bandas, refuerzo de graves, sonido neutro y modo pódcast. El ecualizador requiere firmware 3.18 o posterior. |
| Conexión | Lista de dispositivos vinculados, conexión o desconexión de otros equipos vinculados y acceso a Bluetooth de Windows. |
| Ajustes | Detección de uso, pausa inteligente, bloqueo táctil, comodidad en llamadas, respuesta automática, temporizador de apagado e inicio con Windows. |

Si activas **Iniciar con Windows**, conserva el ejecutable en la misma carpeta. El panel confirma los ajustes leyendo las respuestas de los auriculares. Las actualizaciones de firmware y la personalización auditiva siguen en Smart Control Plus.

## Compilación

Ejecuta `./Compilar.ps1` en PowerShell desde la carpeta del código. Puedes indicar otra ruta con `-Salida`. El proyecto usa .NET Framework y los metadatos de Windows incluidos en Windows 11 x64.

El control Bluetooth utiliza el protocolo GAIA v3 documentado por proyectos de la comunidad. [Mapa de comandos de sennheiser-control](https://github.com/xndbogdan/sennheiser-control/blob/main/PROTOCOL.md) · [momentum-control](https://github.com/Ariazonaa/momentum-control).
