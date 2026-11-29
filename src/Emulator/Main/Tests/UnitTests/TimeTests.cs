//
// Copyright (c) 2010-2022 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Time;

using NUnit.Framework;

namespace Antmicro.Renode.UnitTests
{
    [TestFixture]
    public class TimeTests
    {
        [Test]
        public void ShouldTickWithOneHandler()
        {
            var clocksource = new BaseClockSource();
            var counter = 0;

            clocksource.AddClockEntry(new ClockEntry(2, 1, () => counter++, null, String.Empty) { Value = 0 });
            clocksource.Advance(TimeInterval.FromSeconds(1));
            Assert.AreEqual(0, counter);
            clocksource.Advance(TimeInterval.FromSeconds(1));
            Assert.AreEqual(1, counter);
            clocksource.Advance(TimeInterval.FromSeconds(1));
            Assert.AreEqual(1, counter);
            clocksource.Advance(TimeInterval.FromSeconds(2));
            Assert.AreEqual(2, counter);
        }

        [Test]
        public void ShouldTickWithTwoHandlers()
        {
            var clocksource = new BaseClockSource();
            var counterA = 0;
            var counterB = 0;

            clocksource.AddClockEntry(new ClockEntry(2, 1, () => counterA++, null, String.Empty) { Value = 0 });
            clocksource.AddClockEntry(new ClockEntry(5, 1, () => counterB++, null, String.Empty) { Value = 0 });
            clocksource.Advance(TimeInterval.FromSeconds(2));
            Assert.AreEqual(1, counterA);
            Assert.AreEqual(0, counterB);
            clocksource.Advance(TimeInterval.FromSeconds(2));
            Assert.AreEqual(2, counterA);
            Assert.AreEqual(0, counterB);
            clocksource.Advance(TimeInterval.FromSeconds(1));
            Assert.AreEqual(2, counterA);
            Assert.AreEqual(1, counterB);
        }

        [Test]
        public void ShouldHaveHandlersInSync()
        {
            // we test here whether handler executed by the slower clock entry
            // always "sees" value of the faster one as ten times its own value
            var clockSource = new BaseClockSource();

            Action firstHandler = () =>
            {
            };

            var values = new List<ulong>();

            clockSource.AddClockEntry(new ClockEntry(10000, 10, firstHandler, null, String.Empty));
            clockSource.AddClockEntry(new ClockEntry(10, 1, () => values.Add(clockSource.GetClockEntry(firstHandler).Value), null, String.Empty));

            clockSource.Advance(TimeInterval.FromSeconds(9), true);
            clockSource.Advance(TimeInterval.FromSeconds(8), true);
            clockSource.Advance(TimeInterval.FromSeconds(20), true);

            CollectionAssert.AreEqual(new[] { 100, 200, 300 }, values);
        }

        [Test]
        public void ShouldObserveShorterPeriodClockAfterAdd()
        {
            var clockSource = new BaseClockSource();
            var counterA = 0;
            var counterB = 0;
            Action handlerA = () => counterA++;
            Action handlerB = () => counterB++;
            var entryA = new ClockEntry(1000, 1, handlerA, null, String.Empty) { Value = 0 };
            var entryB = new ClockEntry(100, 1, handlerB, null, String.Empty) { Value = 0 };

            clockSource.AddClockEntry(entryA);
            clockSource.Advance(TimeInterval.FromSeconds(500));
            clockSource.AddClockEntry(entryB);
            entryA = clockSource.GetClockEntry(handlerA);
            entryB = clockSource.GetClockEntry(handlerB);
            Assert.AreEqual(entryA.Value, 500);
            Assert.AreEqual(entryA.Period, 1000);
            Assert.AreEqual(entryB.Value, 0);
            Assert.AreEqual(entryB.Period, 100);

            clockSource.Advance(TimeInterval.FromSeconds(50));
            entryA = clockSource.GetClockEntry(handlerA);
            entryB = clockSource.GetClockEntry(handlerB);
            Assert.AreEqual(counterA, 0);
            Assert.AreEqual(counterB, 0);
            Assert.AreEqual(entryA.Value, 550);
            Assert.AreEqual(entryA.Period, 1000);
            Assert.AreEqual(entryB.Value, 50);
            Assert.AreEqual(entryB.Period, 100);

            clockSource.Advance(TimeInterval.FromSeconds(50));
            entryA = clockSource.GetClockEntry(handlerA);
            entryB = clockSource.GetClockEntry(handlerB);
            Assert.AreEqual(counterA, 0);
            Assert.AreEqual(counterB, 1);
            Assert.AreEqual(entryA.Value, 600);
            Assert.AreEqual(entryA.Period, 1000);
            Assert.AreEqual(entryB.Value, 0);
            Assert.AreEqual(entryB.Period, 100);
        }
    }

    [TestFixture]
    public class TimeIntervalTests
    {
        [Test]
        public void ShouldReturnCorrectResultFromSubstraction()
        {
            var lower = TimeInterval.FromMicroseconds(1242);
            var higher = TimeInterval.FromMicroseconds(1243);

            Assert.AreEqual(TimeInterval.FromMicroseconds(1), higher - lower);
        }

        [Test]
        public void ShouldNotAllowOverflowOnSubstraction()
        {
            var lower = TimeInterval.FromMicroseconds(1242);
            var higher = TimeInterval.FromMicroseconds(1243);

            Assert.Throws<OverflowException>(() => { var dummy = lower - higher; });
        }

        [Test]
        public void ShouldNotAllowOverflowOnAddition()
        {
            var value = TimeInterval.FromMicroseconds(1);

            Assert.Throws<OverflowException>(() => { var dummy = TimeInterval.Maximal + value; });
        }

        [Test]
        public void ShouldConvertInstructionsAtAWholeNumberOfMipsAsBefore()
        {
            Assert.AreEqual(TimeInterval.FromCPUCycles(1234567, 11, out var mipsResiduum), TimeInterval.FromInstructions(1234567, 11000000, out var ipsResiduum));
            Assert.AreEqual(mipsResiduum, ipsResiduum);
            Assert.AreEqual(TimeInterval.FromMicroseconds(1234).ToCPUCycles(11, out var _), TimeInterval.FromMicroseconds(1234).ToInstructions(11000000, out var _));
        }

        [Test]
        public void ShouldConvertInstructionsAtATenthOfAMips()
        {
            // 11.1 MIPS: 111 instructions take exactly 10 us, the rest is the residuum
            Assert.AreEqual(TimeInterval.FromMicroseconds(10), TimeInterval.FromInstructions(111, 11100000, out var residuum));
            Assert.AreEqual(0, residuum);
            Assert.AreEqual(TimeInterval.FromMicroseconds(10), TimeInterval.FromInstructions(150, 11100000, out residuum));
            Assert.AreEqual(39, residuum);
            Assert.AreEqual(111, TimeInterval.FromMicroseconds(10).ToInstructions(11100000, out var _));
        }

        [Test]
        public void ShouldConvertTheMaximalIntervalToTheMaximalInstructions()
        {
            Assert.AreEqual(ulong.MaxValue, TimeInterval.Maximal.ToInstructions(11100000, out var _));
        }
    }
}