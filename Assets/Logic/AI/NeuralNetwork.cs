using System;
using System.Collections.Generic;
using System.Linq;

namespace Assets.Logic.AI
{
    /// <summary>
    /// Red feedforward totalmente conectada con activación tanh en todas las capas (incluida la salida).
    /// No se entrena con gradiente: el algoritmo genético le asigna los parámetros con <see cref="SetParameters"/>.
    /// </summary>
    public class NeuralNetwork
    {
        /// <summary>Neuronas por capa, incluida la de entrada. Ej: {10, 8, 2}.</summary>
        public IReadOnlyList<int> Layers { get; }

        /// <summary>Total de pesos + sesgos = longitud del genoma.</summary>
        public int ParameterCount { get; }

        /// <summary>
        /// Activaciones de cada capa en el último <see cref="Feedforward"/>, empezando por las entradas;
        /// vacío si todavía no se llamó. Sirve para ver lo que "piensa" la red.
        /// </summary>
        public IReadOnlyList<float[]> LastActivations => lastActivations;

        private readonly float[] parameters;
        private float[][] lastActivations = Array.Empty<float[]>();

        /// <summary>
        /// Requiere al menos 2 capas (entrada y salida) y al menos 1 neurona por capa;
        /// si no, lanza <see cref="ArgumentException"/>. Los parámetros arrancan en 0.
        /// </summary>
        public NeuralNetwork(params int[] layers)
        {
            if (layers is null || layers.Length < 2)
                throw new ArgumentException("The network needs at least an input and an output layer", nameof(layers));
            if (layers.Any(neurons => neurons < 1))
                throw new ArgumentException("Every layer needs at least one neuron", nameof(layers));

            Layers = layers.ToArray();
            ParameterCount = CountParameters(layers);
            parameters = new float[ParameterCount];
        }

        /// <summary>
        /// Para cada par de capas consecutivas (n entradas → m salidas) hay n·m pesos + m sesgos.
        /// Ej: {10, 8, 2} → (10·8 + 8) + (8·2 + 2) = 106.
        /// </summary>
        public static int CountParameters(IReadOnlyList<int> layers)
        {
            int count = 0;
            for (int layer = 0; layer < layers.Count - 1; layer++)
                count += layers[layer] * layers[layer + 1] + layers[layer + 1];
            return count;
        }

        /// <summary>
        /// Pasa un genoma de la red <paramref name="from"/> a una red <paramref name="to"/> con las mismas capas pero
        /// igual o más neuronas en cada una. Las neuronas nuevas arrancan con todo en 0: su salida es tanh(0) = 0 y
        /// nadie la escucha, así que la red ancha se comporta exactamente como la original y la evolución puede ir
        /// usándolas. Si alguna capa de <paramref name="to"/> es más chica, lanza <see cref="ArgumentException"/>.
        /// </summary>
        public static float[] Widen(IReadOnlyList<int> from, float[] genome, IReadOnlyList<int> to)
        {
            if (from.Count != to.Count || from.Where((neurons, layer) => neurons > to[layer]).Any())
                throw new ArgumentException($"Cannot widen [{string.Join(", ", from)}] into [{string.Join(", ", to)}]");
            if (genome.Length != CountParameters(from))
                throw new ArgumentException($"The genome must have {CountParameters(from)} genes", nameof(genome));

            var wide = new float[CountParameters(to)];
            int source = 0, target = 0;
            for (int layer = 0; layer < from.Count - 1; layer++)
            {
                for (int neuron = 0; neuron < to[layer + 1]; neuron++)
                {
                    bool old = neuron < from[layer + 1];
                    for (int input = 0; input < to[layer]; input++)
                        wide[target++] = old && input < from[layer] ? genome[source++] : 0;
                    wide[target++] = old ? genome[source++] : 0;
                }
            }
            return wide;
        }

        /// <summary>
        /// Copia el genoma en los pesos y sesgos de la red. Si su longitud no es <see cref="ParameterCount"/>,
        /// lanza <see cref="ArgumentException"/>. La red no debe quedar enlazada al arreglo recibido.
        ///
        /// Orden del genoma, capa por capa y, dentro de cada capa, neurona de salida por neurona de salida:
        ///   [ w(entrada 0 → salida 0), w(entrada 1 → salida 0), …, w(entrada n-1 → salida 0), sesgo(salida 0),
        ///     w(entrada 0 → salida 1), …, sesgo(salida 1),
        ///     … ]
        /// </summary>
        public void SetParameters(float[] genome)
        {
            if (genome is null || genome.Length != ParameterCount)
                throw new ArgumentException($"The genome must have {ParameterCount} genes", nameof(genome));

            Array.Copy(genome, parameters, ParameterCount);
        }

        /// <summary>Peso de la neurona <paramref name="from"/> de la capa <paramref name="layer"/> a la neurona
        /// <paramref name="to"/> de la capa siguiente (capa 0 = entradas).</summary>
        public float Weight(int layer, int from, int to) => parameters[NeuronStart(layer, to) + from];

        /// <summary>Sesgo de la neurona <paramref name="neuron"/> de la capa <paramref name="layer"/> + 1.</summary>
        public float Bias(int layer, int neuron) => parameters[NeuronStart(layer, neuron) + Layers[layer]];

        // Where the genes of a neuron of layer + 1 start: its incoming weights, then its bias.
        private int NeuronStart(int layer, int neuron)
        {
            if (layer < 0 || layer >= Layers.Count - 1 || neuron < 0 || neuron >= Layers[layer + 1])
                throw new ArgumentOutOfRangeException(nameof(layer));

            return CountParameters(Layers.Take(layer + 1).ToArray()) + neuron * (Layers[layer] + 1);
        }

        /// <summary>
        /// Propaga las entradas capa por capa: salida_j = tanh(Σ_i w_ij · entrada_i + sesgo_j).
        /// Si la cantidad de entradas no coincide con la primera capa, lanza <see cref="ArgumentException"/>.
        /// </summary>
        public float[] Feedforward(float[] inputs)
        {
            if (inputs is null || inputs.Length != Layers[0])
                throw new ArgumentException($"The network expects {Layers[0]} inputs", nameof(inputs));

            float[] activations = inputs;
            var trace = new float[Layers.Count][];
            trace[0] = inputs;
            int parameter = 0;

            for (int layer = 1; layer < Layers.Count; layer++)
            {
                var next = new float[Layers[layer]];

                for (int neuron = 0; neuron < next.Length; neuron++)
                {
                    double sum = 0;
                    for (int input = 0; input < activations.Length; input++)
                        sum += parameters[parameter++] * activations[input];
                    sum += parameters[parameter++];

                    next[neuron] = (float)Math.Tanh(sum);
                }

                activations = next;
                trace[layer] = next;
            }

            lastActivations = trace;
            return activations;
        }
    }
}
