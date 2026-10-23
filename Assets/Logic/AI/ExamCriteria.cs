using System.Collections.Generic;

namespace Assets.Logic.AI
{
    /// <summary>Lo que un cerebro logró en la batería del examen: puntajes de 0 a 1 y proporciones.</summary>
    public class ExamResult
    {
        public float Ring;
        public float RandomPoints;
        public float Exploration;
        /// <summary>Proporción de persecuciones en las que alcanzó al que huye.</summary>
        public float ChaseCaught;
        /// <summary>Proporción de duelos que ganó embistiendo al rival.</summary>
        public float DuelWon;
        /// <summary>Proporción de etapas que no son duelo en las que chocó contra un obstáculo.</summary>
        public float Crashed;
        /// <summary>Proporción de duelos en los que chocó contra un obstáculo.</summary>
        public float DuelCrashed;
    }

    /// <summary>
    /// Qué tiene que lograr un cerebro en el examen para considerarse funcional. Umbrales de navegación fijados el
    /// 2026-10-20 con la línea base de 16 cerebros: el mejor especialista de cada escenario apenas los alcanza en el
    /// suyo (anillo 0.65, puntos 0.41, exploración 0.47) y ningún cerebro los pasaba todos. Chocar en 2 de las 7
    /// etapas de entonces aprobaba y en 3 no, de ahí la proporción.
    /// </summary>
    public static class ExamCriteria
    {
        public const float RING = 0.5f;
        public const float RANDOM_POINTS = 0.5f;
        public const float EXPLORATION = 0.4f;
        public const float CHASE_CAUGHT = 0.6f;
        public const float DUEL_WON = 0.5f;
        public const float MAX_CRASHED = 0.3f;
        public const float MAX_DUEL_CRASHED = 0.25f;

        /// <summary>Los criterios que el cerebro no cumple; vacío si aprueba.</summary>
        public static List<string> Failures(ExamResult result)
        {
            var failures = new List<string>();
            AtLeast(failures, "ring", result.Ring, RING);
            AtLeast(failures, "random points", result.RandomPoints, RANDOM_POINTS);
            AtLeast(failures, "exploration", result.Exploration, EXPLORATION);
            AtLeast(failures, "chases caught", result.ChaseCaught, CHASE_CAUGHT);
            AtLeast(failures, "duels won", result.DuelWon, DUEL_WON);
            if (result.Crashed > MAX_CRASHED)
                failures.Add($"crashed {result.Crashed:P0} > {MAX_CRASHED:P0}");
            if (result.DuelCrashed > MAX_DUEL_CRASHED)
                failures.Add($"crashed in duels {result.DuelCrashed:P0} > {MAX_DUEL_CRASHED:P0}");
            return failures;
        }

        private static void AtLeast(List<string> failures, string name, float value, float threshold)
        {
            if (value < threshold)
                failures.Add($"{name} {value:F2} < {threshold:F2}");
        }
    }
}
