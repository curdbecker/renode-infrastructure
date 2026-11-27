//
// Copyright (c) 2026 Curd Becker
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using Antmicro.Renode.Core;

namespace Antmicro.Renode.Peripherals.UART
{
    // Synopsys DesignWare APB UART: the timed 16550 with 32-bit register spacing and the DesignWare registers the
    // UART status (USR), the FIFO levels (TFL, RFL) and the transmission halt (HTX). USR's busy bit is set while
    // characters are sent or received or a FIFO holds data; LCR and divisor latch writes are then ignored and raise
    // the busy detect (IIR 7), which reading USR clears. fifoLevelBits: the width TFL and RFL count in (0: as wide
    // as the depth needs, 8 bits read a full 256-byte FIFO as 0).
    public class DesignWare_APB_UART : NS16550
    {
        public DesignWare_APB_UART(IMachine machine, ulong clockFrequency = 0, int fifoSize = 16, int fifoLevelBits = 0)
            : base(machine, wideRegisters: true, timed: true, clockFrequency: clockFrequency, fifoSize: fifoSize)
        {
            var bits = fifoLevelBits;
            if(bits == 0)
            {
                while((1 << bits) <= fifoSize)
                {
                    bits++;
                }
            }
            levelMask = (1u << bits) - 1;
        }

        public override void Reset()
        {
            base.Reset();
            lock(Lock)
            {
                busyDetect = false;
                halted = false;
            }
        }

        public bool Busy
        {
            get
            {
                if(Receiving)
                {
                    Relies(Detail.BusyWhileReceiving);
                    return true;
                }
                return Transmitting;
            }
        }

        protected override uint? ReadExtended(long index)
        {
            switch((Register)index)
            {
            case Register.UartStatus:
                var status = Busy ? Status.Busy : 0;
                if(TransmitLevel < TransmitDepth)
                {
                    status |= Status.TransmitFifoNotFull;
                }
                if(TransmitLevel == 0)
                {
                    status |= Status.TransmitFifoEmpty;
                }
                if(ReceiveLevel > 0)
                {
                    status |= Status.ReceiveFifoNotEmpty;
                }
                if(ReceiveLevel >= ReceiveDepth)
                {
                    status |= Status.ReceiveFifoFull;
                }
                busyDetect = false;
                UpdateTimed();
                return (uint)status;

            case Register.TransmitFifoLevel:
                return (uint)TransmitLevel & levelMask;

            case Register.ReceiveFifoLevel:
                return (uint)ReceiveLevel & levelMask;

            case Register.HaltTransmit:
                return halted ? 1u : 0u;

            default:
                return null;
            }
        }

        protected override bool WriteExtended(long index, uint value)
        {
            switch((Register)index)
            {
            case Register.HaltTransmit:
                halted = (value & 1) != 0;
                return true;

            case Register.UartStatus:
            case Register.TransmitFifoLevel:
            case Register.ReceiveFifoLevel:
                return true;

            default:
                return false;
            }
        }

        protected override bool AcceptsLineControl()
        {
            if(Busy)
            {
                busyDetect = true;
                return false;
            }
            return true;
        }

        protected override InterruptLevel FurtherCause()
        {
            return busyDetect ? InterruptLevel.BusyDetect : InterruptLevel.NoInterruptsPending;
        }

        protected override bool HoldsTransmission()
        {
            return halted;
        }

        private bool busyDetect;
        private bool halted;
        private readonly uint levelMask;

        // register indices: the offset divided by 4
        private enum Register : long
        {
            UartStatus = 0x7C / 4,
            TransmitFifoLevel = 0x80 / 4,
            ReceiveFifoLevel = 0x84 / 4,
            HaltTransmit = 0xA4 / 4,
        }

        [System.Flags]
        private enum Status : uint
        {
            Busy = 0x01,
            TransmitFifoNotFull = 0x02,
            TransmitFifoEmpty = 0x04,
            ReceiveFifoNotEmpty = 0x08,
            ReceiveFifoFull = 0x10,
        }
    }
}
