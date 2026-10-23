# IA del 2D Car Game: neuroevolución

Los carros los maneja una **red neuronal** cuyos pesos no se entrenan con gradiente: los busca un **algoritmo genético**. Cada generación, una población de redes maneja en la misma pista; las que mejor lo hacen se reproducen (cruce + mutación) y la siguiente generación arranca de ellas.

No hay lógica difusa, aprendizaje por refuerzo con gradiente ni reglas escritas a mano: todo el comportamiento sale de la evolución.

## Índice

- [Arquitectura](#arquitectura)
- [La red neuronal](#la-red-neuronal)
- [El algoritmo genético](#el-algoritmo-genético)
- [Entrenamientos](#entrenamientos)
- [Currículo, validación y examen](#currículo-validación-y-examen)
- [Determinismo](#determinismo)
- [Archivos de cerebros](#archivos-de-cerebros)
- [Cómo usarlo](#cómo-usarlo)
- [Tests y compilación](#tests-y-compilación)

## Arquitectura

| Capa | Carpeta | Qué hay |
|---|---|---|
| Lógica pura (asmdef `CarGame.AI`, sin referencias a Unity) | `Assets/Logic/AI/` | `NeuralNetwork`, `GeneticAlgorithm`, `GeneticSettings`, selección (`TournamentSelection`, `RouletteSelection`), `FitnessAggregator`, `ExamCriteria` |
| Carro manejado por la red | `Assets/Presentation/Car/` | `CarSensors` (rayos), `CarPilot` (observación → red → teclas), `AIDriver` (carga un cerebro en el juego) |
| Entrenamiento | `Assets/Presentation/Training/` | `TrainingManager`, `CurriculumTrainingManager`, `VersusTrainingManager`, `CarAgent`, `DuelAgent` y las tareas (`ITrainingTask`) |
| Interfaz | `Assets/Presentation/UI/`, `Assets/Presentation/Menu/` | Menú principal, HUD, panel de la red (Tab), gráfica de fitness, pausa (Esc) |
| Rivales congelados | `Assets/Resources/Brains/` | `runner.json` y `rival*.json`, usados por el currículo y el examen |

La IA se conecta al juego por la misma abstracción que el teclado: `CarPilot.Drive` devuelve la lista de `InputValue` (adelante, atrás, izquierda, derecha) que leería `CarKeyboardReader`.

## La red neuronal

Feedforward totalmente conectada, **tanh** en todas las capas (`Assets/Logic/AI/NeuralNetwork.cs`).

**Entradas (12)**, todas en [0, 1] o [-1, 1]:

| # | Entrada |
|---|---|
| 0–6 | 7 rayos de distancia de −90° a 90° cada 30° (`CarSensors`), divididos por su alcance de 15 m |
| 7 | Rayo trasero |
| 8 | Velocidad / velocidad máxima |
| 9 | Ángulo del volante / ángulo máximo |
| 10 | Ángulo al objetivo / 180° (positivo = a la izquierda) |
| 11 | Distancia al objetivo / 50 m |

El **objetivo** depende del escenario: el siguiente checkpoint, la celda sin visitar más cercana (exploración), el carro que huye (persecución) o el rival (duelo y juego).

**Salidas (2):** acelerador y volante en [-1, 1]. Con una zona muerta de ±0.3 se convierten en teclas: > 0.3 adelante / izquierda, < −0.3 atrás / derecha.

**Tamaño:**

| Red | Parámetros | Dónde |
|---|---|---|
| 12 → 8 → 2 | 122 | Entrenadores individuales y cerebros viejos |
| 12 → 16 → 2 | 242 | Currículo (desde la fase 4c) |

El **genoma** es el arreglo plano de pesos y sesgos, neurona por neurona: `[w(e0→s0), …, w(en→s0), sesgo(s0), w(e0→s1), …]`. `NeuralNetwork.Widen` agranda un genoma a una red más ancha sin cambiar lo que calcula: las neuronas nuevas arrancan en 0 (salida tanh(0) = 0 y nadie las escucha), así un cerebro de 8 neuronas sirve de semilla para uno de 16.

## El algoritmo genético

`Assets/Logic/AI/GeneticAlgorithm.cs`, sin saber qué representa el genoma.

1. **Población inicial:** genes uniformes en [−InitialRange, InitialRange], o copias mutadas de un cerebro semilla.
2. **Elitismo:** los `EliteCount` (2) mejores pasan sin cambios, al inicio de la población.
3. **Selección:** torneo de 3 (por defecto) o ruleta.
4. **Cruce uniforme:** cada gen viene de uno de los dos padres con probabilidad 0.5.
5. **Mutación gaussiana:** cada gen, con probabilidad 0.1, recibe + N(0, 0.3).

Toda la aleatoriedad sale de un `System.Random` con semilla: la misma semilla repite la misma evolución.

## Entrenamientos

Todos se eligen en el menú principal y corren en `TrainingScene` (el versus en `VersusTrainingScene`). Los agentes no chocan entre sí (capa `Agent`) y sus sensores no los ven: cada genoma se evalúa como si estuviera solo.

| Modo | Tarea | Fitness |
|---|---|---|
| Circuito | `CheckpointTask` en un anillo alrededor de la montaña, que cambia cada N generaciones | Checkpoints alcanzados + cercanía al siguiente |
| Puntos al azar | `CheckpointTask` con checkpoints repartidos por el mapa (`CheckpointCircuit.Scatter`) | Igual |
| Exploración | `ExplorationTask`: el mapa en celdas de 2.5 m; el objetivo es la celda libre sin visitar más cercana | Celdas distintas recorridas |
| Persecución | `ChaseTask`: un carro naranja con un cerebro fijo huye por puntos al azar, 5 s de ventaja | Embestir 2, tocar 1, + hasta 1 por rapidez; si no, hasta 1 por acercarse |
| Versus | Duelos por parejas con las reglas del juego, contra compañeros y un Hall of Fame | Embestir 10, choque de frentes 4, + acercarse y sobrevivir − 3 por chocar |
| Currículo | Todos los anteriores en cada generación (ver abajo) | Combinación normalizada |

Un agente queda fuera de la generación si **choca** contra un obstáculo o si pasa 5 s **sin progresar** en su tarea. Los compañeros con cerebro fijo (`IsRunner`) nunca quedan fuera: si se atascan, siguen.

Las reglas de contacto entre dos carros (`ContactRules`) son geométricas, como en el juego: mi parachoques (círculo) en tu cuerpo (caja) = te embestí; parachoques con parachoques o cuerpo con cuerpo = empate.

## Currículo, validación y examen

Los entrenadores individuales producen especialistas que **olvidan** los otros escenarios (un cerebro de versus no sabe seguir checkpoints). El currículo (`CurriculumTrainingManager`) busca **un solo cerebro que sirva en todo**.

**Cada generación**, cada genoma maneja 5 etapas seguidas:

1. Anillo (60 s)
2. Puntos al azar (60 s)
3. Exploración (60 s)
4. Persecución del `runner.json` congelado (30 s)
5. Duelo contra un rival (30 s): uno de los `rival*.json` congelados o un campeón anterior del currículo (Hall of Fame, hasta 10)

Cada etapa da un puntaje en [0, 1]; chocar quita el 30 % (en el duelo, chocar o ser embestido vale 0). El fitness es `FitnessAggregator.Combine` = 0.5 · promedio + 0.5 · peor, así que fallar un escenario cuesta caro.

**Validación:** cada 10 generaciones los 5 mejores manejan una batería fija que el entrenamiento nunca usa (semilla `ValidationSeed` = 20261018): 3 anillos, 3 recorridos de puntos, la exploración, 3 persecuciones y un duelo contra cada rival congelado. Solo se guarda un cerebro cuando **mejora la validación**, y ese campeón entra al Hall of Fame.

**Examen** (modo "Examinar cerebros"): cualquier cerebro guardado corre la misma batería y recibe un boletín. Escribe los puntajes en su JSON. Para **aprobar** (`ExamCriteria`):

| Criterio | Umbral |
|---|---|
| Anillo | ≥ 0.50 |
| Puntos al azar | ≥ 0.50 |
| Exploración | ≥ 0.40 |
| Persecuciones atrapadas | ≥ 60 % |
| Duelos ganados embistiendo | ≥ 50 % |
| Etapas con choque (sin contar duelos) | ≤ 30 % |
| Duelos con choque | ≤ 25 % |

Los de navegación salieron de medir 16 cerebros (2026-10-20): los mejores especialistas apenas llegaban en su escenario y ninguno pasaba todos.

## Determinismo

Para que la evolución compare genomas y no suerte:

- El entrenador es el único que avanza la simulación: en cada `FixedUpdate` llama a `Tick` de cada agente en orden fijo (`CarWritter.ExternalStep`).
- Los rayos ignoran la capa de los agentes dentro del propio raycast.
- Antes de reiniciar un carro se saca del mundo físico (`body.simulated = false`) para soltar contactos viejos.
- Las baterías de validación y examen usan su propia semilla.

**Comprobación:** la línea `elites a->b` del log. Las élites pasan sin mutar, así que en la misma pista deben repetir su fitness exacto. Si `a != b`, algo dejó de ser determinista.

## Archivos de cerebros

Se guardan en `Application.persistentDataPath` (en Linux, `~/.config/unity3d/DefaultCompany/MovingObject/`):

- `brain-seed<semilla>.json`: circuito, puntos, exploración, persecución y currículo
- `versus-seed<semilla>.json`: versus

```json
{
  "Seed": 242694108, "Generation": 90, "Circuit": 0,
  "Course": "Curriculum",
  "Fitness": 0.31,
  "Layers": [12, 8, 2],
  "Genome": [ ... ],
  "Scores": [ { "Name": "Ring", "Score": 0.44 }, ... ]
}
```

`Course` dice en qué se entrenó; `Scores` lo escribe el examen. En el juego, `AIDriver` carga el archivo elegido en el menú o, en automático, el `versus-seed*` más reciente.

## Cómo usarlo

1. Abrir `MainMenu` (o activar *Car Game → Play From Main Menu*) y dar Play.
2. Elegir el modo, la población, la semilla (0 = al azar) y la velocidad (hasta ×10).
3. Durante el entrenamiento:
   - **Tab:** ver la red del líder en vivo. Clic en un carro para ver la suya; "Auto" vuelve al líder.
   - **Esc:** pausa y volver al menú.
4. Revisar el log (`~/.config/unity3d/Editor.log`): una línea por generación, etapa, validación o boletín.

## Tests y compilación

- Tests EditMode en `Assets/Tests/EditMode/` sobre la lógica pura: red, algoritmo genético, selección, agregador y criterios del examen.
- En Unity: *Window → General → Test Runner → EditMode*.
