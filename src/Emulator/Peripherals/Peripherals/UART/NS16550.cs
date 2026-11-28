//
// Copyright (c) 2010-2018 Antmicro
// Copyright (c) 2011-2015 Realtime Embedded
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.Collections.Generic;

using Antmicro.Migrant;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.UART
{
    // Without `timed`, characters move at once, as this model always did. With it, a character takes its frame time
    // at the rate the divisor and ClockFrequency set (nothing moves while either is 0), the transmit and the receive
    // FIFO hold fifoSize bytes with the FIFOs on (one byte with them off), and the receive trigger levels, the
    // character timeout and the interrupt causes' priorities are a 16550's with that FIFO depth.
    [AllowedTranslations(AllowedTranslation.WordToDoubleWord)]
    public class NS16550 : IBytePeripheral, IDoubleWordPeripheral, IUART, IKnownSize
    {
        public NS16550(IMachine machine = null, bool wideRegisters = false, bool timed = false, ulong clockFrequency = 0, int fifoSize = 16)
        {
            if(timed && machine == null)
            {
                throw new ArgumentException("a timed NS16550 needs its machine");
            }
            this.machine = machine;
            this.timed = timed;
            this.fifoSize = fifoSize;
            ClockFrequency = clockFrequency;
            mode32 = wideRegisters;
            IRQ = new GPIO();
            Reset();
        }

        public void WriteChar(byte value)
        {
            lock(UARTLock)
            {
                if(timed)
                {
                    incoming.Enqueue(value);
                    incomingQueued.Enqueue(Now());
                    Receive();
                    return;
                }
                if((fifoControl & FifoControl.Enable) != 0 || true)//HACK : fifo always enabled
                {
                    recvFifo.Enqueue(value);
                    lineStatus |= LineStatus.DataReady;
                }
                else
                {
                    if((lineStatus & LineStatus.DataReady) != 0)
                    {
                        lineStatus |= LineStatus.OverrunErrorIndicator;
                    }
                    receiverBuffer = value;
                    lineStatus |= LineStatus.DataReady;
                }
                Update();
            }
        }

        public void WriteByte(long offset, byte value)
        {
            Write(offset, value, 1);
        }

        public byte ReadByte(long offset)
        {
            return (byte)Read(offset);
        }

        public virtual void Reset()
        {
            lock(UARTLock)
            {
                receiverBuffer = 0;
                interruptEnable = 0;
                interruptIdentification = InterruptLevel.NoInterruptsPending;
                lineControl = 0;
                lineStatus = LineStatus.TransmitterEmpty | LineStatus.TransmitHoldEmpty;
                modemStatus = ModemStatus.DataCarrierDetect | ModemStatus.DataSetReady | ModemStatus.ClearToSend;
                divider = 0x0C;
                modemControl = ModemControl.ForceDataCarrierDetect;
                scratchRegister = 0;
                transmitNotPending = 0;
                if(timed)
                {
                    // nothing at the other end: CTS inactive; no rate until the divisor is written
                    modemStatus = 0;
                    divider = 0;
                    modemControl = 0;
                    fifoControl = 0;
                    prescaler = 0;
                    recvFifo.Clear();
                    transmitFifo.Clear();
                    transmitQueued.Clear();
                    incoming.Clear();
                    incomingQueued.Clear();
                    shifting = null;
                    receiving = false;
                    overrun = transmitHoldEmpty = timeout = false;
                    generation++; // the characters in flight before the reset end unseen
                    activity = sentAt = receivedAt = TimeInterval.Empty;
                }
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            return Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            Write(offset, value, 4);
        }

        public Bits StopBits
        {
            get
            {
                if((lineControl & LineControl.StopBits) == 0)
                {
                    return Bits.One;
                }
                // is word length is equal to 5? then 1.5 else 2
                return ((byte)lineControl & 3u) == 0 ? Bits.OneAndAHalf : Bits.Two;
            }
        }

        public Parity ParityBit
        {
            get
            {
                if((lineControl & LineControl.ParityEnable) == 0)
                {
                    return Parity.None;
                }
                if((lineControl & LineControl.ForceParity) == 0)
                {
                    return (lineControl & LineControl.EvenParity) == 0 ? Parity.Odd : Parity.Even;
                }
                return (lineControl & LineControl.EvenParity) == 0 ? Parity.Forced1 : Parity.Forced0;
            }
        }

        public uint BaudRate
        {
            get
            {
                var divisor = (16 * (prescaler + 1) * divider);
                return divisor == 0 ? 0 : (uint)(ClockFrequency / (ulong)divisor);
            }
        }

        // the UART's clock (Hz), which a timed UART's rate follows from the next character on
        public ulong ClockFrequency { get; set; }

        // the other end's RTS, the UART's CTS; a change sets MSR's delta
        public bool ClearToSend
        {
            get => (modemStatus & ModemStatus.ClearToSend) != 0;
            set
            {
                lock(UARTLock)
                {
                    if(value == ClearToSend)
                    {
                        return;
                    }
                    modemStatus = (value ? modemStatus | ModemStatus.ClearToSend : modemStatus & ~ModemStatus.ClearToSend) | ModemStatus.DeltaClearToSend;
                    if(timed)
                    {
                        Kick();
                    }
                    Update();
                }
            }
        }

        public GPIO IRQ { get; private set; }

        public virtual long Size
        {
            get
            {
                return 0x100;
            }
        }

        [field: Transient]
        public event Action<byte> CharReceived;

        // a register beyond the 16550's (its index: the offset, divided by 4 with wide registers): its value, or
        // null where there is none
        protected virtual uint? ReadExtended(long index)
        {
            return null;
        }

        // a register beyond the 16550's written; false where there is none
        protected virtual bool WriteExtended(long index, uint value)
        {
            return false;
        }

        // whether LCR, or the divisor latch, takes a write now
        protected virtual bool AcceptsLineControl()
        {
            return true;
        }

        // the cause after the 16550's own, the lowest in priority; NoInterruptsPending where there is none
        protected virtual InterruptLevel FurtherCause()
        {
            return InterruptLevel.NoInterruptsPending;
        }

        // the interrupt request, a level
        protected virtual void Signal(bool pending)
        {
            IRQ.Set(pending);
        }

        // a store to THR of size bytes: the bytes it queues, least significant first
        protected virtual IEnumerable<byte> Transmitted(uint value, int size)
        {
            yield return (byte)value;
        }

        // the UART's clock now (Hz), which a timed UART's next character takes its time from
        protected virtual double Clock => ClockFrequency;

        // the bit times, in samples, a character takes: 16 a bit, 10 bits (8N1)
        protected virtual ulong SamplesPerCharacter()
        {
            Relies(Detail.FrameEightNoneOne);
            return 16 * 10;
        }

        // whether the transmitter holds, the FIFO kept
        protected virtual bool HoldsTransmission()
        {
            return false;
        }

        // a byte that arrived into the receive FIFO, or overran it
        protected virtual void ByteReceived()
        {
        }

        // an IER write that made a cause pending which was not before
        protected virtual void CauseEnabled()
        {
        }

        // a detail of the timed model's behaviour that a result rests on, at the moment it does
        protected virtual void Relies(Detail detail)
        {
        }

        // the highest pending cause, IIR bits 3:0 (timed)
        protected InterruptLevel Cause()
        {
            if((interruptEnable & InterruptEnableLevel.ReceiverLineStatus) != 0 && overrun)
            {
                return InterruptLevel.ReceiverLineStatusIrq;
            }
            if((interruptEnable & InterruptEnableLevel.ReceiverData) != 0)
            {
                if(recvFifo.Count > 0 && recvFifo.Count >= TriggerLevel())
                {
                    return InterruptLevel.ReceiverDataIrq;
                }
                if(timeout)
                {
                    return InterruptLevel.CharacterTimeoutIndication;
                }
            }
            if((interruptEnable & InterruptEnableLevel.TransmitterHoldingReg) != 0 && transmitHoldEmpty)
            {
                return InterruptLevel.TransmitterHoldingRegEmpty;
            }
            if((interruptEnable & InterruptEnableLevel.ModemStatus) != 0 && (modemStatus & ModemStatus.AnyDelta) != 0)
            {
                return InterruptLevel.ModemStatusIrq;
            }
            return FurtherCause();
        }

        // the interrupt request recomputed (timed)
        protected void UpdateTimed()
        {
            Signal(Cause() != InterruptLevel.NoInterruptsPending);
        }

        protected bool FifosEnabled => (fifoControl & FifoControl.Enable) != 0;

        protected int TransmitDepth => FifosEnabled ? fifoSize : 1;

        protected int ReceiveDepth
        {
            get
            {
                if(!FifosEnabled)
                {
                    return 1;
                }
                Relies(Detail.ReceiveDepth);
                return fifoSize;
            }
        }

        protected int TransmitLevel => transmitFifo.Count;

        protected int ReceiveLevel => recvFifo.Count;

        protected bool Transmitting => transmitFifo.Count > 0 || shifting != null;

        protected bool Receiving => recvFifo.Count > 0 || receiving;

        protected object Lock => UARTLock;

        protected readonly IMachine machine;

        protected enum Detail
        {
            FrameEightNoneOne,   // a character takes 10 bit times whatever LCR's frame
            BackToBack,          // characters follow each other without idle time
            LineAtTheRate,       // the other end sends at the UART's rate, every character arriving whole
            ReceiveDepth,        // the receive FIFO is as deep as the transmit FIFO
            BusyWhileReceiving,  // busy while the receive FIFO holds data or a character arrives
            ReceiveTrigger,      // FCR bits 7:6: 1 byte, a quarter, a half, 2 less than the depth
            CharacterTimeout,    // the timeout pends after 4 characters' time without a byte received or read
        }

        private uint Read(long offset)
        {
            var originalOffset = offset;
            if(mode32 && ((offset % 4) == 0))
            {
                offset = offset / 4;
            }
            lock(UARTLock)
            {
                if(timed)
                {
                    return ReadTimed(offset, originalOffset);
                }
                byte value = 0x0;
                if((lineControl & LineControl.DivisorLatchAccess) != 0)
                {
                    switch((Register)offset)
                    {
                    case Register.DivisorLatchL:
                        value = (byte)(divider & 0xFF);
                        goto ret;

                    case Register.DivisorLatchH:
                        value = (byte)((divider >> 8) & 0xFF);
                        goto ret;
                    }
                }
                else
                {
                    switch((Register)offset)
                    {
                    case Register.Data:
                        if((fifoControl & FifoControl.Enable) != 0 || true /*HACK*/)
                        {
                            if(recvFifo.Count > 0)
                            {
                                value = recvFifo.Dequeue();
                            }
                            else
                            {
                                value = 0;
                            }
                            if(recvFifo.Count == 0)
                            {
                                lineStatus &= ~(LineStatus.DataReady | LineStatus.BreakIrqIndicator);
                            }
                        }
                        else
                        {
                            value = receiverBuffer;
                            lineStatus &= ~(LineStatus.DataReady | LineStatus.BreakIrqIndicator);
                        }
                        Update();
                        if((modemControl & ModemControl.Loopback) == 0)
                        {
                            /* in loopback mode, don't receive any data */
                        }

                        break;

                    case Register.InterruptEnable:
                        value = (byte)interruptEnable;
                        break;

                    case Register.InterruptIdentification:
                        value = (byte)interruptIdentification;
                        if((value & MaskInterruptId) == (byte)InterruptLevel.TransmitterHoldingRegEmpty)
                        {
                            transmitNotPending = 0;
                            Update();
                        }
                        break;

                    case Register.LineControl:
                        value = (byte)lineControl;
                        break;

                    case Register.ModemControl:
                        //this.DebugLog("modem control read");
                        value = (byte)modemControl;
                        break;

                    case Register.LineStatusHack: //TODO: HACK! Why does it work?
                        goto case Register.LineStatus;

                    case Register.LineStatus:
                        value = (byte)lineStatus;
                        if((lineStatus & (LineStatus.BreakIrqIndicator | LineStatus.OverrunErrorIndicator)) != 0)
                        {
                            lineStatus &= ~(LineStatus.BreakIrqIndicator | LineStatus.OverrunErrorIndicator);
                            Update();
                        }
                        lineStatus &= ~(LineStatus.OverrunErrorIndicator | LineStatus.ParityErrorIndicator | LineStatus.FrameErrorIndicator | LineStatus.BreakIrqIndicator | LineStatus.ReceiverFIFOError);
                        break;

                    case Register.ModemStatusRegister:
                        //    this.DebugLog("6 modem control read");
                        if((modemControl & ModemControl.Loopback) != 0)
                        {
                            /* in loopback, the modem output pins are connected to the inputs */
                            value = (byte)(((byte)modemControl & 0x0c) << 4);
                            value |= (byte)(((byte)modemControl & 0x02) << 3);
                            value |= (byte)(((byte)modemControl & 0x01) << 5);
                        }
                        else
                        {
                            value = (byte)modemStatus;
                            /* Clear delta bits & msr int after read, if they were set */
                            if((modemStatus & ModemStatus.AnyDelta) != 0)
                            {
                                modemStatus &= (ModemStatus)0xF0;
                                Update();
                            }
                        }
                        break;

                    case Register.TriggerLevelScratchpad:
                        value = scratchRegister;
                        break;

                    case Register.MultiModeControl0:
                        this.Log(LogLevel.Warning, "Unsupported read from LIN configuration register at offset 0x{0:X}.", originalOffset);
                        break;
                    case Register.MultiModeControl1:
                        this.Log(LogLevel.Warning, "Unsupported read from RZI configuration register at offset 0x{0:X}.", originalOffset);
                        break;
                    case Register.MultiModeControl2:
                    case Register.MultiModeInterruptEnable:
                    case Register.TransmitterTimeGuard:
                    case Register.ReceiverTimeOut:
                        this.Log(LogLevel.Warning, "Unsupported read from multi-mode configuration register at offset 0x{0:X}.", originalOffset);
                        break;
                    case Register.FractionalDivisor:
                    case Register.GlitchFilter:
                        this.Log(LogLevel.Warning, "Unsupported read from configuration register at offset 0x{0:X}.", originalOffset);
                        break;

                    default:
                        var extended = ReadExtended(offset);
                        if(extended.HasValue)
                        {
                            return extended.Value;
                        }
                        this.LogUnhandledRead(originalOffset);
                        break;
                    }
                }
            ret:
                return value;
            }
        }

        private void Write(long offset, uint fullValue, int size)
        {
            var value = (byte)fullValue;
            var originalOffset = offset;
            if(mode32 && ((offset % 4) == 0))
            {
                offset = offset / 4;
            }
            lock(UARTLock)
            {
                if(timed)
                {
                    WriteTimed(offset, originalOffset, fullValue, size);
                    return;
                }
                if((lineControl & LineControl.DivisorLatchAccess) != 0)
                {
                    switch((Register)offset)
                    {
                    case Register.DivisorLatchL:
                        divider = (ushort)((divider & 0xff00) | value);
                        return;

                    case Register.DivisorLatchH:
                        divider = (ushort)((divider & 0x00ff) | (value << 8));
                        return;

                    case Register.PrescalerDivision:
                        prescaler = (byte)(value & 0x0f);
                        return;
                    }
                }

                switch((Register)offset)
                {
                case Register.Data:
                    var handler = CharReceived;
                    if(handler != null)
                    {
                        handler((byte)(value & 0xFF));
                    }

                    transmitNotPending = 0;
                    lineStatus &= ~LineStatus.TransmitHoldEmpty;
                    if((fifoControl & FifoControl.IsEnabled) != 0)
                    {
                        lineStatus &= ~LineStatus.TransmitterEmpty;
                    }
                    Update();

                    if((fifoControl & FifoControl.IsEnabled) == 0 || (interruptEnable & InterruptEnableLevel.ProgrammableTransmitHoldEmptyInterruptMode) == 0)
                    {
                        lineStatus |= LineStatus.TransmitHoldEmpty;
                    }
                    lineStatus |= LineStatus.TransmitterEmpty;
                    transmitNotPending = 1;
                    Update();
                    break;

                case Register.InterruptEnable:
                    interruptEnable = (InterruptEnableLevel)value;
                    if((fifoControl & FifoControl.IsEnabled) != 0 && (interruptEnable & InterruptEnableLevel.ProgrammableTransmitHoldEmptyInterruptMode) != 0)
                    {
                        lineStatus &= ~LineStatus.TransmitHoldEmpty;
                    }

                    if((lineStatus & LineStatus.TransmitHoldEmpty) != 0)
                    {
                        transmitNotPending = 1;
                        Update();
                    }
                    break;

                case Register.FIFOControl:
                    var val = (FifoControl)value;
                    if(fifoControl == val)
                    {
                        break;
                    }
                    /* Did the enable/disable flag change? If so, make sure FIFOs get flushed */
                    if(((val ^ fifoControl) & FifoControl.Enable) != 0)
                    {
                        val |= (FifoControl.TransmitReset | FifoControl.ReceiveReset);
                    }

                    /* FIFO clear */
                    if((val & FifoControl.ReceiveReset) != 0)
                    {
                        recvFifo.Clear();
                    }
                    if((val & FifoControl.TransmitReset) != 0)
                    {
                        //clear xmit
                    }

                    if((val & FifoControl.Enable) != 0)
                    {
                        interruptIdentification |= (InterruptLevel)FifoControl.IsEnabled;
                        /* Set RECV_FIFO trigger Level */
                        switch(val & (FifoControl)0XC0)
                        {
                        case FifoControl.IrqTriggerLevel1:
                            interruptTriggerLevel = 1;
                            break;
                        case FifoControl.IrqTriggerLevel2:
                            interruptTriggerLevel = 4;
                            break;
                        case FifoControl.IrqTriggerLevel3:
                            interruptTriggerLevel = 8;
                            break;
                        case FifoControl.IrqTriggerLevel4:
                            interruptTriggerLevel = 14;
                            break;
                        }
                    }
                    else
                    {
                        interruptIdentification &= (InterruptLevel)unchecked((byte)(~FifoControl.IsEnabled));
                    }
                    /* Set fifoControl - or at least the bits in it that are supposed to "stick" */
                    fifoControl = (val & (FifoControl)0xC9);
                    Update();
                    break;

                case Register.LineControl:
                    lineControl = (LineControl)value;
                    break;

                case Register.ModemControl:
                    modemControl = (ModemControl)(value & 0x1F);
                    break;

                case Register.LineStatus:
                    //Linux should not write here, but it does
                    break;

                case Register.TriggerLevelScratchpad:
                    scratchRegister = value;
                    break;

                case Register.MultiModeControl0:
                    this.Log(LogLevel.Warning, "Unsupported write to LIN mode configuration register at offset 0x{0:X}.", originalOffset);
                    break;
                case Register.MultiModeControl1:
                    this.Log(LogLevel.Warning, "Unsupported write to RZI mode configuration register at offset 0x{0:X}.", originalOffset);
                    break;
                case Register.MultiModeControl2:
                case Register.MultiModeInterruptEnable:
                case Register.TransmitterTimeGuard:
                case Register.ReceiverTimeOut:
                    this.Log(LogLevel.Warning, "Unsupported write to multi-mode configuration register at offset 0x{0:X}.", originalOffset);
                    break;
                case Register.FractionalDivisor:
                case Register.GlitchFilter:
                    this.Log(LogLevel.Warning, "Unsupported write to configuration register at offset 0x{0:X}.", originalOffset);
                    break;

                default:
                    if(!WriteExtended(offset, fullValue))
                    {
                        this.LogUnhandledWrite(originalOffset, value);
                    }
                    break;
                }
            }
        }

        private bool DivisorLatchAccess => (lineControl & LineControl.DivisorLatchAccess) != 0;

        private uint ReadTimed(long offset, long originalOffset)
        {
            Kick();
            var register = (Register)offset;
            if(DivisorLatchAccess && (register == Register.DivisorLatchL || register == Register.DivisorLatchH))
            {
                return register == Register.DivisorLatchL ? (uint)(divider & 0xFF) : (uint)(divider >> 8);
            }
            switch(register)
            {
            case Register.Data:
                var data = recvFifo.Count > 0 ? recvFifo.Dequeue() : (byte)0;
                timeout = false;
                activity = Now();
                Watch();
                UpdateTimed();
                return data;

            case Register.InterruptEnable:
                return (uint)interruptEnable;

            case Register.InterruptIdentification:
                var cause = Cause();
                if(cause == InterruptLevel.TransmitterHoldingRegEmpty)
                {
                    transmitHoldEmpty = false;
                    UpdateTimed();
                }
                return (uint)cause | (FifosEnabled ? (uint)FifoControl.IsEnabled : 0);

            case Register.LineControl:
                return (uint)lineControl;

            case Register.ModemControl:
                return (uint)modemControl;

            case Register.LineStatus:
                var status = recvFifo.Count > 0 ? LineStatus.DataReady : 0;
                if(overrun)
                {
                    status |= LineStatus.OverrunErrorIndicator;
                }
                if(transmitFifo.Count == 0)
                {
                    status |= LineStatus.TransmitHoldEmpty;
                    if(shifting == null)
                    {
                        status |= LineStatus.TransmitterEmpty;
                    }
                }
                overrun = false;
                UpdateTimed();
                return (uint)status;

            case Register.ModemStatusRegister:
                var modem = (uint)(modemStatus & (ModemStatus.ClearToSend | ModemStatus.DeltaClearToSend));
                modemStatus &= ~ModemStatus.AnyDelta;
                UpdateTimed();
                return modem;

            case Register.TriggerLevelScratchpad:
                return scratchRegister;

            default:
                var extended = ReadExtended(offset);
                if(extended.HasValue)
                {
                    return extended.Value;
                }
                this.LogUnhandledRead(originalOffset);
                return 0;
            }
        }

        private void WriteTimed(long offset, long originalOffset, uint fullValue, int size)
        {
            var value = (byte)fullValue;
            var register = (Register)offset;
            var latch = DivisorLatchAccess && (register == Register.DivisorLatchL || register == Register.DivisorLatchH);
            if((register == Register.LineControl || latch) && !AcceptsLineControl())
            {
                UpdateTimed();
                return;
            }
            if(latch)
            {
                divider = register == Register.DivisorLatchL ? (ushort)((divider & 0xFF00) | value) : (ushort)((divider & 0x00FF) | (value << 8));
                Kick();
                return;
            }
            switch(register)
            {
            case Register.Data:
                foreach(var b in Transmitted(fullValue, size))
                {
                    if(transmitFifo.Count < TransmitDepth)
                    {
                        transmitFifo.Enqueue(b);
                        transmitQueued.Enqueue(Now());
                    }
                }
                transmitHoldEmpty = false;
                break;

            case Register.InterruptEnable:
                var pending = Cause() != InterruptLevel.NoInterruptsPending;
                interruptEnable = (InterruptEnableLevel)(value & 0x0F);
                if((interruptEnable & InterruptEnableLevel.TransmitterHoldingReg) != 0 && transmitFifo.Count == 0)
                {
                    transmitHoldEmpty = true;
                }
                if(!pending && Cause() != InterruptLevel.NoInterruptsPending)
                {
                    CauseEnabled();
                }
                break;

            case Register.FIFOControl:
                var was = FifosEnabled;
                var control = (FifoControl)value;
                fifoControl = control & (FifoControl.Enable | FifoControl.DMAModeSelect | FifoControl.IsEnabled);
                if(FifosEnabled != was || (control & FifoControl.ReceiveReset) != 0)
                {
                    recvFifo.Clear();
                    timeout = false;
                }
                if(FifosEnabled != was || (control & FifoControl.TransmitReset) != 0)
                {
                    transmitFifo.Clear();
                    transmitQueued.Clear();
                    transmitHoldEmpty = (interruptEnable & InterruptEnableLevel.TransmitterHoldingReg) != 0;
                }
                break;

            case Register.LineControl:
                lineControl = (LineControl)value;
                break;

            case Register.ModemControl:
                modemControl = (ModemControl)(value & 0x3F);
                break;

            case Register.TriggerLevelScratchpad:
                scratchRegister = value;
                break;

            case Register.LineStatus:
            case Register.ModemStatusRegister:
                break;

            default:
                if(!WriteExtended(offset, fullValue))
                {
                    this.LogUnhandledWrite(originalOffset, value);
                    return;
                }
                break;
            }
            Kick();
            UpdateTimed();
        }

        private int TriggerLevel()
        {
            var level = ((byte)fifoControl & 0xC0) >> 6;
            if(!FifosEnabled || level == 0)
            {
                return 1;
            }
            Relies(Detail.ReceiveTrigger);
            return level == 1 ? fifoSize / 4 : level == 2 ? fifoSize / 2 : fifoSize - 2;
        }

        // the CPU's time synced only on its own thread: the bus also names a CPU for a thread that once ran one
        private TimeInterval Now()
        {
            if(machine.SystemBus.TryGetCurrentCPU(out var cpu) && cpu.OnPossessedThread)
            {
                cpu.SyncTime();
            }
            return machine.ElapsedVirtualTime.TimeElapsed;
        }

        // the time a character takes at the UART's rate; null without a clock or a divisor
        private TimeInterval? CharacterTime()
        {
            var clock = Clock;
            if(divider == 0 || clock <= 0)
            {
                return null;
            }
            var samples = (ulong)divider * (ulong)(prescaler + 1) * SamplesPerCharacter();
            var nanoseconds = (ulong)Math.Ceiling(samples * 1e9 / clock);
            return TimeInterval.FromNanoseconds(Math.Max(1UL, nanoseconds));
        }

        // the transmitter and the receiver going on where they can
        private void Kick()
        {
            Send();
            Receive();
        }

        // a character's start: one that follows the character before back to back at that one's end, though the
        // event of the end may be handled later (the machine's events with several CPUs at the end of a quantum), and
        // not before its byte was queued; one on an idle line now
        private TimeInterval Start(bool following, TimeInterval previousEnd, TimeInterval queued)
        {
            if(following)
            {
                return previousEnd > queued ? previousEnd : queued;
            }
            var now = Now();
            return previousEnd > now ? previousEnd : now;
        }

        private void At(TimeInterval end, Action action)
        {
            var now = Now();
            machine.ScheduleAction(end > now ? end - now : TimeInterval.Empty, _ =>
            {
                lock(UARTLock)
                {
                    action();
                }
            });
        }

        private void Send(bool following = false)
        {
            if(shifting != null || transmitFifo.Count == 0 || HoldsTransmission())
            {
                return;
            }
            if((modemControl & ModemControl.AutoFlowControl) != 0 && !ClearToSend)
            {
                return;
            }
            var time = CharacterTime();
            if(time == null)
            {
                return;
            }
            Relies(Detail.BackToBack);
            shifting = transmitFifo.Dequeue();
            var queued = transmitQueued.Dequeue();
            if(transmitFifo.Count == 0)
            {
                transmitHoldEmpty = true;
            }
            var end = Start(following, sentAt, queued) + time.Value;
            var at = generation;
            At(end, () => Sent(at, end));
            UpdateTimed();
        }

        private void Sent(int at, TimeInterval end)
        {
            if(at != generation || shifting == null)
            {
                return;
            }
            var b = shifting.Value;
            shifting = null;
            sentAt = end;
            if((modemControl & ModemControl.Loopback) != 0)
            {
                Arrived(b);
            }
            else
            {
                CharReceived?.Invoke(b);
            }
            Send(following: true);
            Receive();
            UpdateTimed();
        }

        private void Receive(bool following = false)
        {
            if(receiving || incoming.Count == 0)
            {
                return;
            }
            var time = CharacterTime();
            if(time == null)
            {
                return;
            }
            Relies(Detail.LineAtTheRate);
            receiving = true;
            var b = incoming.Dequeue();
            var end = Start(following, receivedAt, incomingQueued.Dequeue()) + time.Value;
            var at = generation;
            At(end, () =>
            {
                if(at != generation)
                {
                    return;
                }
                receiving = false;
                receivedAt = end;
                Arrived(b);
                Send();
                Receive(following: true);
            });
        }

        // a received byte into the receive FIFO, an overrun where it is full
        private void Arrived(byte b)
        {
            if(recvFifo.Count >= ReceiveDepth)
            {
                overrun = true;
            }
            else
            {
                recvFifo.Enqueue(b);
            }
            timeout = false;
            activity = Now();
            ByteReceived();
            Watch();
            UpdateTimed();
        }

        // the character timeout's check, four characters' time from now
        private void Watch()
        {
            var time = recvFifo.Count > 0 && FifosEnabled ? CharacterTime() : null;
            if(time == null)
            {
                return;
            }
            var at = generation;
            var since = activity;
            At(Now() + TimeInterval.FromTicks(time.Value.Ticks * CharacterTimeoutCharacters), () =>
            {
                if(at == generation && since == activity && recvFifo.Count > 0 && recvFifo.Count < TriggerLevel())
                {
                    Relies(Detail.CharacterTimeout);
                    timeout = true;
                    UpdateTimed();
                }
            });
        }

        private void Update()
        {
            var interruptId = InterruptLevel.NoInterruptsPending;
            if(((interruptEnable & InterruptEnableLevel.ReceiverLineStatus) != 0) && ((lineStatus & LineStatus.InterruptAny) != 0))
            {
                interruptId = InterruptLevel.ReceiverLineStatusIrq;
            }
            else if(((interruptEnable & InterruptEnableLevel.ReceiverData) != 0) && ((lineStatus & LineStatus.DataReady) != 0) && (((fifoControl & FifoControl.Enable) == 0) || true /* HACK */ || recvFifo.Count > interruptTriggerLevel))
            {
                interruptId = InterruptLevel.ReceiverDataIrq;
            }
            else if(((interruptEnable & InterruptEnableLevel.TransmitterHoldingReg) != 0) && (transmitNotPending != 0))
            {
                interruptId = InterruptLevel.TransmitterHoldingRegEmpty;
            }
            else if(((interruptEnable & InterruptEnableLevel.ModemStatus) != 0) && ((modemStatus & ModemStatus.AnyDelta) != 0))
            {
                interruptId = InterruptLevel.ModemStatusIrq;
            }

            interruptIdentification = interruptId | (interruptIdentification & (InterruptLevel)0xF0);

            if(interruptId != InterruptLevel.NoInterruptsPending)
            {
                this.NoisyLog("IRQ true");
                Signal(true);
            }
            else
            {
                this.NoisyLog("IRQ false");
                Signal(false);
            }
        }

        private InterruptEnableLevel interruptEnable;
        private InterruptLevel interruptIdentification;
        /* read only */
        private LineControl lineControl;
        private ModemControl modemControl;
        private LineStatus lineStatus;
        /* read only */
        private ModemStatus modemStatus;
        /* read only */
        private FifoControl fifoControl;
        private byte scratchRegister;

        private byte interruptTriggerLevel;
        private ushort divider;
        private byte prescaler;
        private byte receiverBuffer;
        /* receive register */
        private int transmitNotPending;

        // the timed model's state
        private byte? shifting; // the byte being sent
        private bool receiving; // a character on its way in
        private bool overrun;
        private bool transmitHoldEmpty; // the THR empty cause pending
        private bool timeout; // the character timeout pending
        private int generation; // the reset the characters in flight belong to
        private TimeInterval activity; // when a byte was last received or read
        private TimeInterval sentAt; // when the last character sent ended
        private TimeInterval receivedAt; // when the last character received ended

        private readonly Queue<byte> recvFifo = new Queue<byte>();
        private readonly Queue<byte> transmitFifo = new Queue<byte>();
        private readonly Queue<byte> incoming = new Queue<byte>(); // the bytes the other end sends, not begun
        private readonly Queue<TimeInterval> transmitQueued = new Queue<TimeInterval>(); // when each FIFO byte was queued
        private readonly Queue<TimeInterval> incomingQueued = new Queue<TimeInterval>(); // when each incoming byte came
        private readonly object UARTLock = new object();
        private readonly bool mode32;
        private readonly bool timed;
        private readonly int fifoSize;

        private const int ReceiveFIFOSize = 16;
        private const byte MaskInterruptId = 0x06;
        /* Mask for the interrupt ID */
        private const ulong CharacterTimeoutCharacters = 4;

        private enum Register : uint
        {
            Data = 0x00,
            DivisorLatchL = 0x00,
            // the same as Data but accessible only when DLAB bit is set
            InterruptEnable = 0x01,
            DivisorLatchH = 0x01,
            // the same as Interrupt enabel but accessible only when DLAB bit is set
            InterruptIdentification = 0x02,
            FIFOControl = 0x02,
            LineControl = 0x03,
            ModemControl = 0x04,
            LineStatus = 0x05,
            PrescalerDivision = 0x05,
            // the same as Line Status but accessible only when DLAB bit is set
            LineStatusHack = 0x14,
            ModemStatusRegister = 0x06,
            TriggerLevelScratchpad = 0x07,

            MultiModeInterruptEnable = 0x09,
            MultiModeControl0 = 0x0C,
            MultiModeControl1 = 0x0D,
            MultiModeControl2 = 0x0E,
            FractionalDivisor = 0x0F,
            GlitchFilter = 0x11,
            TransmitterTimeGuard = 0x12,
            ReceiverTimeOut = 0x13
        }

        [Flags]
        private enum LineControl : byte
        {
            DivisorLatchAccess = 0x80,
            ParityEnable = 0x08,
            EvenParity = 0x10,
            ForceParity = 0x20,
            StopBits = 0x04,
            WordLengthH = 0x02,
            WordLengthL = 0x01
        }

        /*
         * Interrupt trigger levels. The byte-counts are for 16550A - in newer UARTs the byte-count for each ITL is higher.
         */
        [Flags]
        protected enum InterruptLevel : byte
        {
            NoInterruptsPending = 0x01,
            TransmitterHoldingRegEmpty = 0x02,
            ReceiverDataIrq = 0x04,
            ReceiverLineStatusIrq = 0x06,
            BusyDetect = 0x07,
            /* DesignWare: LCR written while busy */
            CharacterTimeoutIndication = 0x0C,
            ModemStatusIrq = 0x00
            /* "Other" irq - NoInterrupts is disabled, but no other bit is enabled, so check in another register */
        }

        [Flags]
        private enum InterruptEnableLevel : byte
        {
            ProgrammableTransmitHoldEmptyInterruptMode = 0x80,
            ModemStatus = 0x08,
            ReceiverLineStatus = 0x04,
            TransmitterHoldingReg = 0x02,
            ReceiverData = 0x01
        }

        /*
         * These are the definitions for the Modem Control Register
         * KKRU: This comment is useful as hell.
         */
        [Flags]
        private enum ModemControl : byte
        {
            AutoFlowControl = 0x20,
            Loopback = 0x10,
            ForceDataCarrierDetect = 0x08,
            ForceRingIndicator = 0x04,
            ForceRequestToSend = 0x02,
            ForceDataTerminalReady = 0x01
        }

        /*
         * These are the definitions for the Modem Status Register
         */
        [Flags]
        private enum ModemStatus : byte
        {
            DataCarrierDetect = 0x80,
            RingIndicator = 0x40,
            DataSetReady = 0x20,
            ClearToSend = 0x10,
            DeltaDataCarrierDetect = 0x08,
            TrailingEdgeRingIndicator = 0x04,
            DeltaDataSetReady = 0x02,
            DeltaClearToSend = 0x01,
            AnyDelta = 0x0F
        }

        /*
         * These are the definitions for the Line Status Register
         */
        [Flags]
        private enum LineStatus : byte
        {
            ReceiverFIFOError = 0x80,
            TransmitterEmpty = 0x40,
            TransmitHoldEmpty = 0x20,
            BreakIrqIndicator = 0x10,
            FrameErrorIndicator = 0x08,
            ParityErrorIndicator = 0x04,
            OverrunErrorIndicator = 0x02,
            DataReady = 0x01,
            InterruptAny = 0x1E
        }

        /*
         * These are the definitions for the FIFO Control Register
         */
        [Flags]
        private enum FifoControl : byte
        {
            Enable = 0x01,
            ReceiveReset = 0x02,
            TransmitReset = 0x04,
            DMAModeSelect = 0x08,

            IsEnabledNotFunc = 0x80,
            IsEnabled = 0xC0,

            IrqTriggerLevel1 = 0x00,
            IrqTriggerLevel2 = 0x40,
            IrqTriggerLevel3 = 0x80,
            IrqTriggerLevel4 = 0xC0
        }
    }
}
