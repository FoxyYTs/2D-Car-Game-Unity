using Assets.Logic.AI;
using NUnit.Framework;

namespace Assets.Tests.EditMode
{
    public class ExamCriteriaTests
    {
        private static ExamResult Passing() => new()
        {
            Ring = 0.5f, RandomPoints = 0.5f, Exploration = 0.4f, ChaseCaught = 0.6f, DuelWon = 0.5f,
            Crashed = 2 / 7f, DuelCrashed = 0.25f
        };

        [Test]
        public void Failures_IsEmptyWhenEveryThresholdIsMet()
        {
            CollectionAssert.IsEmpty(ExamCriteria.Failures(Passing()));
        }

        [Test]
        public void Failures_ListsEachMissedThreshold()
        {
            // The curriculum champion of the baseline: good at nothing in particular.
            var result = Passing();
            result.Ring = 0.44f;
            result.RandomPoints = 0.41f;
            result.Exploration = 0.25f;

            Assert.AreEqual(3, ExamCriteria.Failures(result).Count);
        }

        [Test]
        public void Failures_CountsCrashesOnTheirOwn()
        {
            var result = Passing();
            result.Crashed = 3 / 7f;

            var failures = ExamCriteria.Failures(result);

            Assert.AreEqual(1, failures.Count);
            StringAssert.Contains("crashed", failures[0]);
        }

        [Test]
        public void Failures_JudgesChaseAndDuel()
        {
            var result = Passing();
            result.ChaseCaught = 0.5f;
            result.DuelWon = 0.4f;
            result.DuelCrashed = 0.5f;

            Assert.AreEqual(3, ExamCriteria.Failures(result).Count);
        }
    }
}
