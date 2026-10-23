using Assets.Logic.AI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using CourseKind = TrainingManager.CourseKind;

// Evolves brains that must do well everywhere. Every generation each genome drives, one stage after another, a ring,
// a random-points course, the exploration map, a chase and a duel; each stage gives a score normalized to [0, 1] and
// the fitness combines them, so an easy environment cannot hide one where the brain fails.
// Chase and duel pair every agent with a car driven by a fixed brain: the runner (Resources/Brains/runner.json) along
// random points, or a rival that hunts it back, picked from the frozen rivals (Resources/Brains/rival*.json) and the
// curriculum's own past champions (the hall of fame).
// Every ValidateEvery generations the best genomes drive a fixed battery of courses that training never uses. That
// score is comparable between generations and between runs (the battery comes from ValidationSeed and only the
// frozen rivals), and a brain is only saved when it beats the best validation so far.
public class CurriculumTrainingManager : MonoBehaviour, IHudSource, IFitnessHistory
{
    private class Stage
    {
        public CourseKind Kind;
        // Checkpoint layout of the ring and random-points stages, and the runner's course in a chase.
        public Vector2[] Checkpoints;
        // Duel only.
        public float[] Rival;
        public string RivalName;
    }

    private static readonly CourseKind[] ENVIRONMENTS =
        { CourseKind.Ring, CourseKind.RandomPoints, CourseKind.Exploration, CourseKind.Chase, CourseKind.Duel };

    // Folder in Resources with the frozen runner and rivals: part of the project, so the exam does not depend on
    // the brains of persistentDataPath.
    private const string FROZEN_FOLDER = "Brains";
    private const string RUNNER_BRAIN = "runner";
    private const string RIVAL_PREFIX = "rival";

    [Header("Scene")]
    [Tooltip("Inactive car that every agent is cloned from; its pose is the starting line.")]
    public CarAgent AgentTemplate;
    public CheckpointCircuit Circuit;

    [Header("Population")]
    [Min(1)] public int PopulationSize = 30;
    [Min(1)] public int HiddenNeurons = 16;
    [Tooltip("0 picks a different seed on every run; the one used is logged, so a run can be repeated.")]
    public int Seed = 0;
    [Tooltip("File in Application.persistentDataPath to start from: mutated copies of it, widened to HiddenNeurons " +
             "without changing how it drives. Empty: random weights.")]
    public string SeedBrainFile = "";

    [Header("Evolution")]
    public TrainingManager.SelectionMethod Selection = TrainingManager.SelectionMethod.Tournament;
    [Min(1)] public int TournamentSize = 3;
    [Min(0)] public int EliteCount = 2;
    [Range(0, 1)] public float MutationRate = 0.1f;
    [Min(0)] public float MutationSigma = 0.3f;

    [Header("Stages")]
    [Min(1)] public float StageSeconds = 60;
    [Range(1, 10)] public float SimulationSpeed = 1;
    [Tooltip("New training courses (and duel rival) every this many generations.")]
    [Min(1)] public int CircuitChangeEvery = 10;
    [Min(0.5f)] public float ExplorationCellSize = 2.5f;

    [Header("Chase and duel")]
    [Tooltip("Length of the chase and duel stages: catching takes less than driving a whole course.")]
    [Min(1)] public float PairStageSeconds = 30;
    [Tooltip("Seconds the runner drives before the agent starts chasing.")]
    [Min(0)] public float RunnerHeadStart = 5;
    [Min(1)] public float ChaseStartDistance = 6;
    [Tooltip("Where the rival of a duel starts, from the agents' start: CarB of the versus scene is 20 m right of CarA.")]
    public Vector2 RivalOffset = new(20, 0);
    [Tooltip("Validation champions kept as duel rivals, besides the frozen ones.")]
    [Min(0)] public int HallOfFameSize = 10;

    [Header("Scoring")]
    [Tooltip("Laps of the ring worth a full score.")]
    [Min(1)] public int RingLaps = 2;
    [Tooltip("Share of a stage's score lost by crashing into an obstacle: without it, agents learned to explore " +
             "at full speed until they crashed. Crashing in a duel loses it: the score is 0.")]
    [Range(0, 1)] public float CrashPenalty = 0.3f;
    [Tooltip("Weight of the worst environment in the combined fitness (the rest is the average).")]
    [Range(0, 1)] public float WorstWeight = 0.5f;

    [Header("Validation")]
    [Min(1)] public int ValidateEvery = 10;
    [Min(1)] public int ValidationCandidates = 5;
    [Tooltip("Always the same, so validation scores compare across runs.")]
    public int ValidationSeed = 20261018;
    [Min(1)] public int ValidationRings = 3;
    [Min(1)] public int ValidationPointCourses = 3;
    [Min(1)] public int ValidationChases = 3;

    [Header("Exam")]
    [Tooltip("Brain files to examine instead of training (empty list: every brain that fits these cars). " +
             "Null trains. Each brain drives the validation battery once and gets a report card.")]
    [HideInInspector] public List<string> ExamFiles;

    public int Generation { get; private set; }
    public float LastGenerationBest { get; private set; }
    public float BestValidation { get; private set; }
    public List<Vector2> History { get; } = new();
    public List<int> CircuitStarts { get; } = new();

    private CarAgent[] agents;
    // Partner of agent i in a chase and in a duel.
    private CarAgent[] runners;
    private CarAgent[] rivals;
    private CheckpointTask[] checkpointTasks;
    private ExplorationTask[] explorationTasks;
    private ChaseTask[] chaseTasks;
    private ChaseTask[] duelTasks;
    private GeneticAlgorithm genetics;
    private System.Random random;
    private float[][] population;
    private int[] layers;
    private int seed;
    private List<Vector2> freeCells;

    private float[] runnerGenome;
    private List<(string name, float[] genome)> frozenRivals;
    private readonly List<(string name, float[] genome)> hallOfFame = new();

    private List<Stage> trainingStages;
    private List<Stage> validationStages;
    // The stages being driven and, for each slot, the population index it drives.
    private List<Stage> stages;
    private int[] genomeOf;
    private int stageIndex;
    private float[][] scores;
    private bool validating;
    private float elapsed;
    private float[] expectedEliteFitness = Array.Empty<float>();
    private string lastValidation = "";

    private bool Examining => ExamFiles != null;
    private List<BrainLibrary.Entry> examBrains;
    // Outcome of each slot on each stage, for the report card.
    private CarAgent.Outcome[][] outcomes;
    private ChaseTask.Ending[][] endings;
    private string[][] obstacles;
    private readonly List<string> examReport = new();
    private bool examDone;

    private string SavePath => Path.Combine(Application.persistentDataPath, $"{TrainingManager.BRAIN_FILE_PREFIX}{seed}.json");
    private Stage CurrentStage => stages[stageIndex];
    private static bool IsPair(CourseKind kind) => kind is CourseKind.Chase or CourseKind.Duel;
    private float StageLength(CourseKind kind) => IsPair(kind) ? PairStageSeconds : StageSeconds;

    void Start()
    {
        if (AgentTemplate == null || Circuit == null || Circuit.Count == 0)
        {
            Debug.LogError("CurriculumTrainingManager needs an agent template and a circuit with at least one checkpoint.");
            enabled = false;
            return;
        }

        AgentTemplate.gameObject.SetActive(false);
        layers = new[] { AgentTemplate.InputCount, HiddenNeurons, CarPilot.OUTPUTS };
        if (Examining && !LoadExamBrains() || !LoadFrozenBrains())
        {
            enabled = false;
            return;
        }
        freeCells = ExplorationTask.FreeCells(Circuit.ArenaMin, Circuit.ArenaMax, ExplorationCellSize, Circuit.ObstacleMask);

        seed = Seed != 0 ? Seed : Math.Max(1, Environment.TickCount & int.MaxValue);
        random = new System.Random(seed);
        Debug.Log($"Curriculum training seed {seed} (set it as Seed to repeat this run); brains are saved to {SavePath}. " +
                  $"Network [{string.Join(", ", layers)}]. Exploration map: {freeCells.Count} free cells of {ExplorationCellSize} m");

        ISelection selection = Selection == TrainingManager.SelectionMethod.Roulette
                                   ? new RouletteSelection()
                                   : new TournamentSelection(TournamentSize);
        genetics = new GeneticAlgorithm(new GeneticSettings
        {
            PopulationSize = PopulationSize,
            EliteCount = Math.Min(EliteCount, PopulationSize),
            MutationRate = MutationRate,
            MutationSigma = MutationSigma
        }, selection, random);

        float step = Time.fixedDeltaTime;
        agents = Enumerable.Range(0, PopulationSize).Select(SpawnAgent).ToArray();
        runners = Enumerable.Range(0, PopulationSize).Select(SpawnRunner).ToArray();
        rivals = Enumerable.Range(0, PopulationSize).Select(SpawnRival).ToArray();
        checkpointTasks = agents.Select(_ => new CheckpointTask(Circuit)).ToArray();
        explorationTasks = agents.Select(_ => new ExplorationTask(Circuit.ArenaMin, Circuit.ArenaMax, ExplorationCellSize, freeCells)).ToArray();
        chaseTasks = runners.Select(runner => new ChaseTask(runner, step, PairStageSeconds - RunnerHeadStart)).ToArray();
        duelTasks = rivals.Select(rival => new ChaseTask(rival, step, PairStageSeconds)).ToArray();
        population = Examining
                         ? examBrains.Select(entry => entry.Brain.Genome).ToArray()
                         : SeedPopulation();

        // Its own random, so the battery does not depend on the training seed.
        validationStages = BuildStages(new System.Random(ValidationSeed), ValidationRings, ValidationPointCourses,
                                       ValidationChases, frozenRivals);
        trainingStages = TrainingStages();

        Generation = 1;
        if (Examining)
            StartValidation(Enumerable.Range(0, PopulationSize).ToArray());
        else
            StartGeneration();
    }

    // Every brain of ExamFiles (or every one, if empty) whose inputs and outputs fit these cars.
    private bool LoadExamBrains()
    {
        examBrains = BrainLibrary.List().Where(entry => ExamFiles.Count == 0 || ExamFiles.Contains(entry.File))
                                 .Where(entry => Fits(entry.Brain))
                                 .ToList();
        if (examBrains.Count == 0)
        {
            Debug.LogError("There is no brain to examine that fits these cars.");
            return false;
        }

        PopulationSize = examBrains.Count;
        Debug.Log($"Examining {examBrains.Count} brains: {string.Join(", ", examBrains.Select(entry => entry.File))}");
        return true;
    }

    private bool Fits(TrainingManager.SavedBrain brain) =>
        brain.Layers[0] == AgentTemplate.InputCount && brain.Layers[brain.Layers.Length - 1] == CarPilot.OUTPUTS;

    // The frozen brains may be narrower than this network: they are widened, which keeps how they drive.
    private float[] Widened(TrainingManager.SavedBrain brain) => NeuralNetwork.Widen(brain.Layers, brain.Genome, layers);

    private bool LoadFrozenBrains()
    {
        var files = Resources.LoadAll<TextAsset>(FROZEN_FOLDER).OrderBy(file => file.name).ToArray();
        var runner = files.FirstOrDefault(file => file.name == RUNNER_BRAIN);
        frozenRivals = files.Where(file => file.name.StartsWith(RIVAL_PREFIX))
                            .Select(file => (file.name, Widened(JsonUtility.FromJson<TrainingManager.SavedBrain>(file.text))))
                            .ToList();
        if (runner == null || frozenRivals.Count == 0)
        {
            Debug.LogError($"The curriculum needs Resources/{FROZEN_FOLDER}/{RUNNER_BRAIN}.json and at least one " +
                           $"{RIVAL_PREFIX}*.json there.");
            return false;
        }

        runnerGenome = Widened(JsonUtility.FromJson<TrainingManager.SavedBrain>(runner.text));
        Debug.Log($"Chase runner: {RUNNER_BRAIN}; duel rivals: {string.Join(", ", frozenRivals.Select(rival => rival.name))}");
        return true;
    }

    // Mutated copies of SeedBrainFile (the first one unchanged), or random weights.
    private float[][] SeedPopulation()
    {
        if (string.IsNullOrEmpty(SeedBrainFile))
            return genetics.CreatePopulation(NeuralNetwork.CountParameters(layers));

        var entry = BrainLibrary.List().FirstOrDefault(brain => brain.File == SeedBrainFile);
        if (entry is null || !Fits(entry.Brain) || entry.Brain.Layers.Length != layers.Length ||
            entry.Brain.Layers[1] > HiddenNeurons)
        {
            Debug.LogWarning($"{SeedBrainFile} is missing or does not fit [{string.Join(", ", layers)}]: training starts from random weights.");
            return genetics.CreatePopulation(NeuralNetwork.CountParameters(layers));
        }

        Debug.Log($"Seeded from {entry.File} ([{string.Join(", ", entry.Brain.Layers)}], generation {entry.Brain.Generation})");
        var genome = Widened(entry.Brain);
        var copies = new float[PopulationSize][];
        for (int i = 0; i < copies.Length; i++)
        {
            copies[i] = genome.ToArray();
            if (i > 0)
                genetics.Mutate(copies[i]);
        }
        return copies;
    }

    void Update()
    {
        if (!PauseMenu.Paused)
            Time.timeScale = examDone ? 1 : SimulationSpeed;
    }

    void OnDisable()
    {
        Time.timeScale = 1;
    }

    // Like the other trainers, the manager alone advances the simulation, so runs are repeatable.
    void FixedUpdate()
    {
        if (agents is null || examDone)
            return;

        float deltaTime = Time.fixedDeltaTime;
        var kind = CurrentStage.Kind;
        // Benched partners do not move.
        foreach (var partner in runners.Concat(rivals))
            partner.Tick(deltaTime);
        bool waiting = kind == CourseKind.Chase && elapsed < RunnerHeadStart;
        if (!waiting)
            foreach (var agent in agents)
                agent.Tick(deltaTime);
        elapsed += deltaTime;

        if (IsPair(kind) && !waiting)
            ResolvePairs(kind);

        if (elapsed >= StageLength(kind) || agents.All(agent => !agent.Alive))
            EndStage();
    }

    private CarAgent SpawnAgent(int index)
    {
        var agent = Instantiate(AgentTemplate, AgentTemplate.transform.parent);
        agent.name = $"Agent {index}";
        agent.gameObject.SetActive(true);
        // Examined brains may differ in their hidden layers.
        agent.Setup(new CheckpointTask(Circuit), new NeuralNetwork(Examining ? examBrains[index].Brain.Layers : layers));
        return agent;
    }

    // Setup takes the current pose as the partner's start.
    private CarAgent SpawnPartner(string name, Vector3 position, ITrainingTask task)
    {
        var partner = Instantiate(AgentTemplate, AgentTemplate.transform.parent);
        partner.name = name;
        partner.transform.position = position;
        partner.GetComponent<SpriteRenderer>().color = TrainingManager.RUNNER_COLOR;
        partner.IsRunner = true;
        partner.gameObject.SetActive(true);
        partner.Setup(task, new NeuralNetwork(layers));
        return partner;
    }

    private CarAgent SpawnRunner(int index) =>
        SpawnPartner($"Runner {index}", TrainingManager.BehindIfFree(AgentTemplate.transform, ChaseStartDistance, Circuit),
                     new CheckpointTask(Circuit));

    // The rival chases its agent: its own score is never used.
    private CarAgent SpawnRival(int index) =>
        SpawnPartner($"Rival {index}", AgentTemplate.transform.position + (Vector3)RivalOffset,
                     new ChaseTask(agents[index], Time.fixedDeltaTime, PairStageSeconds));

    // Rings, random-points courses, the exploration map, chases and one duel per rival, in that order.
    private List<Stage> BuildStages(System.Random source, int rings, int pointCourses, int chases,
                                    IEnumerable<(string name, float[] genome)> duelRivals)
    {
        var built = new List<Stage>();
        for (int i = 0; i < rings; i++)
        {
            Circuit.Rearrange(source);
            built.Add(new Stage { Kind = CourseKind.Ring, Checkpoints = Circuit.Positions });
        }
        for (int i = 0; i < pointCourses; i++)
        {
            Circuit.Scatter(source, AgentTemplate.transform.position);
            built.Add(new Stage { Kind = CourseKind.RandomPoints, Checkpoints = Circuit.Positions });
        }
        built.Add(new Stage { Kind = CourseKind.Exploration });
        for (int i = 0; i < chases; i++)
        {
            Circuit.Scatter(source, AgentTemplate.transform.position);
            built.Add(new Stage { Kind = CourseKind.Chase, Checkpoints = Circuit.Positions });
        }
        foreach (var (name, genome) in duelRivals)
            built.Add(new Stage { Kind = CourseKind.Duel, Rival = genome, RivalName = name });
        return built;
    }

    // One stage of each environment; the rival comes from the frozen ones and the hall of fame.
    private List<Stage> TrainingStages()
    {
        var pool = frozenRivals.Concat(hallOfFame).ToList();
        return BuildStages(random, 1, 1, 1, new[] { pool[random.Next(pool.Count)] });
    }

    private void StartGeneration()
    {
        validating = false;
        stages = trainingStages;
        genomeOf = Enumerable.Range(0, PopulationSize).ToArray();
        StartStages();
    }

    private void StartValidation(int[] candidates)
    {
        validating = true;
        stages = validationStages;
        genomeOf = candidates;
        StartStages();
    }

    private void StartStages()
    {
        scores = genomeOf.Select(_ => new float[stages.Count]).ToArray();
        outcomes = genomeOf.Select(_ => new CarAgent.Outcome[stages.Count]).ToArray();
        endings = genomeOf.Select(_ => new ChaseTask.Ending[stages.Count]).ToArray();
        obstacles = genomeOf.Select(_ => new string[stages.Count]).ToArray();
        stageIndex = 0;
        StartStage();
    }

    private void StartStage()
    {
        var stage = CurrentStage;
        bool usesCircuit = stage.Kind is CourseKind.Ring or CourseKind.RandomPoints or CourseKind.Chase;
        Circuit.gameObject.SetActive(usesCircuit);
        if (usesCircuit)
            Circuit.Positions = stage.Checkpoints;

        elapsed = 0;
        for (int slot = 0; slot < agents.Length; slot++)
        {
            bool playing = slot < genomeOf.Length;
            // Partners first: a chase measures its starting distance to the partner.
            if (playing && stage.Kind == CourseKind.Chase)
                runners[slot].Begin(runnerGenome);
            else
                runners[slot].Bench();
            if (playing && stage.Kind == CourseKind.Duel)
                rivals[slot].Begin(stage.Rival);
            else
                rivals[slot].Bench();

            if (!playing)
            {
                agents[slot].Bench();
                continue;
            }

            agents[slot].UseTask(stage.Kind switch
            {
                CourseKind.Exploration => explorationTasks[slot],
                CourseKind.Chase => chaseTasks[slot],
                CourseKind.Duel => duelTasks[slot],
                _ => checkpointTasks[slot]
            });
            agents[slot].Begin(population[genomeOf[slot]]);
        }
    }

    // A chase or duel ends at the first contact: ramming wins, being rammed in a duel loses, the rest is a touch.
    private void ResolvePairs(CourseKind kind)
    {
        // Contacts are checked on the poses just set, not on the ones of the last physics step.
        Physics2D.SyncTransforms();

        for (int slot = 0; slot < genomeOf.Length; slot++)
        {
            var agent = agents[slot];
            var partner = kind == CourseKind.Chase ? runners[slot] : rivals[slot];
            if (!agent.Alive)
            {
                // Crashed or stalled: nothing left to chase.
                if (partner.Alive)
                    partner.Finish();
                continue;
            }

            var contact = ContactRules.Resolve(agent, partner);
            if (contact == ContactRules.Contact.None)
                continue;

            ((ChaseTask)agent.Task).End(contact switch
            {
                ContactRules.Contact.FirstRams => ChaseTask.Ending.Rammed,
                ContactRules.Contact.SecondRams when kind == CourseKind.Duel => ChaseTask.Ending.WasRammed,
                _ => ChaseTask.Ending.Touched
            });
            agent.Finish();
            partner.Finish();
        }
    }

    private void EndStage()
    {
        var stage = CurrentStage;
        for (int slot = 0; slot < genomeOf.Length; slot++)
        {
            var agent = agents[slot];
            scores[slot][stageIndex] = Score(agent, stage);
            outcomes[slot][stageIndex] = agent.Result;
            endings[slot][stageIndex] = IsPair(stage.Kind) ? ((ChaseTask)agent.Task).Result : ChaseTask.Ending.None;
            obstacles[slot][stageIndex] = agent.Result == CarAgent.Outcome.Crashed ? agent.CrashedInto : null;
        }

        if (!validating)
            LogStage(stage);

        stageIndex++;
        if (stageIndex < stages.Count)
            StartStage();
        else if (validating)
            EndValidation();
        else
            EndGeneration();
    }

    // How well the agent did on this stage, from 0 to 1.
    private float Score(CarAgent agent, Stage stage)
    {
        bool crashed = agent.Result == CarAgent.Outcome.Crashed;
        if (crashed && stage.Kind == CourseKind.Duel)
            return 0;

        float fitness = agent.Fitness;
        float score = stage.Kind switch
        {
            CourseKind.Ring => fitness / (Circuit.Count * RingLaps),
            CourseKind.RandomPoints => fitness / Circuit.Count,
            CourseKind.Exploration => fitness / Math.Max(1, freeCells.Count),
            _ => fitness / ChaseTask.MAX_SCORE
        };

        if (crashed)
            score *= 1 - CrashPenalty;
        return Mathf.Clamp01(score);
    }

    private void LogStage(Stage stage)
    {
        var stageScores = scores.Select(row => row[stageIndex]).ToArray();
        int crashed = agents.Count(agent => agent.Result == CarAgent.Outcome.Crashed);
        int stalled = agents.Count(agent => agent.Result == CarAgent.Outcome.Stalled);
        int finished = agents.Count(agent => agent.Result == CarAgent.Outcome.Finished);
        string contacts = "";
        if (IsPair(stage.Kind))
        {
            var stageEndings = endings.Select(row => row[stageIndex]).ToArray();
            contacts = $"; rammed {stageEndings.Count(ending => ending == ChaseTask.Ending.Rammed)}, " +
                       $"touched {stageEndings.Count(ending => ending == ChaseTask.Ending.Touched)}, " +
                       $"was rammed {stageEndings.Count(ending => ending == ChaseTask.Ending.WasRammed)}";
        }
        string rival = stage.Kind == CourseKind.Duel ? $" vs {stage.RivalName}" : "";
        Debug.Log($"Generation {Generation} {stage.Kind}{rival}: best {stageScores.Max():F2}, average {stageScores.Average():F2}; " +
                  $"crashed {crashed}, stalled {stalled}, finished {finished}, out of time {agents.Length - crashed - stalled - finished}{contacts}");
    }

    private void EndGeneration()
    {
        var fitness = scores.Select(row => FitnessAggregator.Combine(row, WorstWeight)).ToArray();
        int best = Array.IndexOf(fitness, fitness.Max());

        LastGenerationBest = fitness[best];
        History.Add(new Vector2(LastGenerationBest, fitness.Average()));
        string bestScores = string.Join(", ", stages.Select((stage, i) => $"{stage.Kind} {scores[best][i]:F2}"));
        Debug.Log($"Generation {Generation}: best {LastGenerationBest:F3} ({bestScores}), average {fitness.Average():F3}" +
                  EliteReplay(fitness));

        expectedEliteFitness = fitness.OrderByDescending(value => value).Take(genetics.Settings.EliteCount).ToArray();
        pendingFitness = fitness;

        if (Generation % ValidateEvery == 0)
        {
            var candidates = Enumerable.Range(0, PopulationSize)
                                       .OrderByDescending(individual => fitness[individual])
                                       .Take(Math.Min(ValidationCandidates, PopulationSize))
                                       .ToArray();
            StartValidation(candidates);
        }
        else
            NextGeneration();
    }

    private float[] pendingFitness;

    private void NextGeneration()
    {
        population = genetics.NextGeneration(population, pendingFitness);
        Generation++;

        if ((Generation - 1) % CircuitChangeEvery == 0)
        {
            trainingStages = TrainingStages();
            CircuitStarts.Add(History.Count);
            // The elites were scored on the previous courses: their fitness is not expected to repeat.
            expectedEliteFitness = Array.Empty<float>();
        }

        StartGeneration();
    }

    // Stages of the same kind are averaged first, so the battery's several rings weigh as much as its one map.
    private void EndValidation()
    {
        if (Examining)
        {
            EndExam();
            return;
        }

        int champion = -1;
        float championScore = -1;
        EnvironmentScores championScores = null;
        var lines = new List<string>();

        for (int slot = 0; slot < genomeOf.Length; slot++)
        {
            var byEnvironment = ByEnvironment(scores[slot]);
            float combined = FitnessAggregator.Combine(byEnvironment.Values, WorstWeight);
            lines.Add($"{combined:F3} ({byEnvironment}; {Rates(Result(slot, byEnvironment))})");
            if (combined > championScore)
            {
                champion = genomeOf[slot];
                championScore = combined;
                championScores = byEnvironment;
            }
        }

        bool improved = championScore > BestValidation;
        lastValidation = $"{championScore:F3} ({championScores})";
        Debug.Log($"Validation after generation {Generation}: {string.Join("; ", lines)}. " +
                  (improved ? $"New best (was {BestValidation:F3})." : $"Best so far is still {BestValidation:F3}."));

        if (improved)
        {
            BestValidation = championScore;
            Save(population[champion], championScore, championScores);
            JoinHallOfFame(population[champion]);
        }

        NextGeneration();
    }

    private void JoinHallOfFame(float[] genome)
    {
        if (HallOfFameSize == 0)
            return;
        hallOfFame.Add(($"champion of generation {Generation}", genome.ToArray()));
        if (hallOfFame.Count > HallOfFameSize)
            hallOfFame.RemoveAt(0);
    }

    // What the slot achieved on the battery, for ExamCriteria.
    private ExamResult Result(int slot, EnvironmentScores byEnvironment)
    {
        float Share(Func<Stage, bool> stageFilter, Func<int, bool> happened)
        {
            var indexes = Enumerable.Range(0, stages.Count).Where(i => stageFilter(stages[i])).ToArray();
            return indexes.Length == 0 ? 0 : indexes.Count(happened) / (float)indexes.Length;
        }

        bool Crashed(int i) => outcomes[slot][i] == CarAgent.Outcome.Crashed;
        return new ExamResult
        {
            Ring = byEnvironment.Values[0],
            RandomPoints = byEnvironment.Values[1],
            Exploration = byEnvironment.Values[2],
            ChaseCaught = Share(stage => stage.Kind == CourseKind.Chase,
                                i => endings[slot][i] is ChaseTask.Ending.Rammed or ChaseTask.Ending.Touched),
            DuelWon = Share(stage => stage.Kind == CourseKind.Duel, i => endings[slot][i] == ChaseTask.Ending.Rammed),
            Crashed = Share(stage => stage.Kind != CourseKind.Duel, Crashed),
            DuelCrashed = Share(stage => stage.Kind == CourseKind.Duel, Crashed)
        };
    }

    private static string Rates(ExamResult result) =>
        $"caught {result.ChaseCaught:P0}, duels won {result.DuelWon:P0}, crashed {result.Crashed:P0}, " +
        $"crashed in duels {result.DuelCrashed:P0}";

    // One line per brain, best first: score per environment and how its stages ended. The scores are written into
    // the brain's file, so the menu shows them.
    private void EndExam()
    {
        examDone = true;
        var cards = new List<(float combined, string line)>();

        for (int slot = 0; slot < genomeOf.Length; slot++)
        {
            var entry = examBrains[genomeOf[slot]];
            var byEnvironment = ByEnvironment(scores[slot]);
            float combined = FitnessAggregator.Combine(byEnvironment.Values, WorstWeight);

            var result = Result(slot, byEnvironment);
            int stalls = outcomes[slot].Count(outcome => outcome == CarAgent.Outcome.Stalled);
            var hit = obstacles[slot].Where(name => name != null).GroupBy(name => name)
                                     .Select(group => $"{group.Key} {group.Count()}").ToArray();
            var failures = ExamCriteria.Failures(result);
            string verdict = failures.Count == 0 ? "PASSED" : $"FAILED: {string.Join(", ", failures)}";
            string line = $"{entry.File}: {combined:F3} ({byEnvironment}); {Rates(result)}" +
                          (hit.Length > 0 ? $" ({string.Join(", ", hit)})" : "") + $", stalled {stalls}. {verdict}";
            cards.Add((combined, line));
            WriteScores(entry, byEnvironment);
        }

        foreach (var (_, line) in cards.OrderByDescending(card => card.combined))
        {
            examReport.Add(line);
            Debug.Log($"Exam: {line}");
        }
    }

    private static void WriteScores(BrainLibrary.Entry entry, EnvironmentScores environmentScores)
    {
        string path = Path.Combine(Application.persistentDataPath, entry.File);
        var brain = JsonUtility.FromJson<TrainingManager.SavedBrain>(File.ReadAllText(path));
        brain.Scores = environmentScores.ToSaved();
        File.WriteAllText(path, JsonUtility.ToJson(brain, true));
    }

    private class EnvironmentScores
    {
        public readonly float[] Values = new float[ENVIRONMENTS.Length];

        public override string ToString() =>
            string.Join(", ", ENVIRONMENTS.Select((kind, i) => $"{kind} {Values[i]:F2}"));

        public TrainingManager.EnvironmentScore[] ToSaved() =>
            ENVIRONMENTS.Select((kind, i) => new TrainingManager.EnvironmentScore { Name = kind.ToString(), Score = Values[i] })
                        .ToArray();
    }

    private EnvironmentScores ByEnvironment(float[] stageScores)
    {
        var result = new EnvironmentScores();
        for (int e = 0; e < ENVIRONMENTS.Length; e++)
        {
            var ofKind = stages.Select((stage, i) => (stage, i)).Where(pair => pair.stage.Kind == ENVIRONMENTS[e]).ToArray();
            result.Values[e] = ofKind.Length == 0 ? 0 : ofKind.Average(pair => stageScores[pair.i]);
        }
        return result;
    }

    // The elites open the population (see GeneticAlgorithm.NextGeneration), so they are the first agents.
    private string EliteReplay(float[] fitness)
    {
        if (expectedEliteFitness.Length == 0)
            return "";

        var replays = expectedEliteFitness.Select((expected, i) => $"{expected:F3}->{fitness[i]:F3}");
        return $", elites {string.Join(" ", replays)}";
    }

    private void Save(float[] genome, float fitness, EnvironmentScores environmentScores)
    {
        var brain = new TrainingManager.SavedBrain
        {
            Seed = seed,
            Generation = Generation,
            Course = "Curriculum",
            Fitness = fitness,
            Layers = layers,
            Genome = genome,
            Scores = environmentScores.ToSaved()
        };
        File.WriteAllText(SavePath, JsonUtility.ToJson(brain, true));
        Debug.Log($"Saved the validation champion of generation {Generation} ({environmentScores}) to {SavePath}");
    }

    private static string StageName(Stage stage) => stage.Kind switch
    {
        CourseKind.Ring => "anillo",
        CourseKind.RandomPoints => "puntos al azar",
        CourseKind.Exploration => "exploración",
        CourseKind.Chase => "persecución",
        _ => $"duelo contra {stage.RivalName}"
    };

    public bool ShowHud => agents != null;
    public string HudTitle => Examining ? (examDone ? "Examen terminado" : $"Examen de {PopulationSize} cerebros")
                            : validating ? $"Validación tras la generación {Generation}" : $"Generación {Generation}";
    public bool HasSpeed => true;
    public float Speed { get => SimulationSpeed; set => SimulationSpeed = value; }

    // The HUD is narrow: the best few brains, the full report is in the log.
    public IEnumerable<string> HudLines => examDone
                                               ? examReport.Take(6).Append(examReport.Count > 6 ? $"… y {examReport.Count - 6} más en el log" : "")
                                               : StatusLines;

    private IEnumerable<string> StatusLines => new[]
    {
        $"Etapa {stageIndex + 1} / {stages.Count}: {StageName(CurrentStage)}",
        $"Vivos {agents.Count(agent => agent.Alive)} / {genomeOf.Length}",
        $"Tiempo {elapsed:F1} / {StageLength(CurrentStage.Kind):F0} s",
        $"Mejor de la generación anterior {LastGenerationBest:F3}",
        $"Mejor validación {(lastValidation == "" ? "-" : $"{BestValidation:F3}")}",
        $"Cada {ValidateEvery} generaciones se validan los {ValidationCandidates} mejores"
    };
}
