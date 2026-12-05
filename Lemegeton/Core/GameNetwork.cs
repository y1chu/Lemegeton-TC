using Dalamud.Game.Network;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Network;
using Serilog;
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Lemegeton.Core
{

    internal class GameNetwork : IDisposable
    {

        public delegate void OnNetworkMessageDelegate(nint dataPtr, ushort opCode, uint sourceActorId, uint targetActorId,
            NetworkMessageDirection direction, byte? obfuscationKey, int bodyLength);

        public event OnNetworkMessageDelegate? NetworkMessage;

        private Hook<PacketDispatcher.Delegates.OnReceivePacket> processZonePacketDownHook;
        private long receivedPackets;
        private long forwardedPackets;
        private long rejectedPacketLengths;
        private int lastPacketLength;
        private int lastOpcode;

        internal string GetDiagnostics() =>
            $"hookEnabled={processZonePacketDownHook?.IsEnabled == true}; " +
            $"received={Interlocked.Read(ref receivedPackets)}; forwarded={Interlocked.Read(ref forwardedPackets)}; " +
            $"rejectedLength={Interlocked.Read(ref rejectedPacketLengths)}; subscribers={NetworkMessage?.GetInvocationList().Length ?? 0}; " +
            $"lastPrefixValue={Volatile.Read(ref lastPacketLength)}; lastOpcode={Volatile.Read(ref lastOpcode)}";

        public GameNetwork(IGameInteropProvider io)
        {
            unsafe
            {
                var onReceivePacketAddress = (nint)PacketDispatcher.StaticVirtualTablePointer->OnReceivePacket;
                processZonePacketDownHook = io.HookFromAddress<PacketDispatcher.Delegates.OnReceivePacket>(onReceivePacketAddress, this.ProcessZonePacketDownDetour);
                processZonePacketDownHook.Enable();
            }
        }

        public void Dispose()
        {
            if (processZonePacketDownHook != null)
            {
                processZonePacketDownHook.Dispose();
                processZonePacketDownHook = null;
            }
        }

        private unsafe void ProcessZonePacketDownDetour(PacketDispatcher* dispatcher, uint targetId, IntPtr dataPtr)
        {
            Interlocked.Increment(ref receivedPackets);

            // Go back 0x10 to get back to the start of the packet header
            dataPtr -= 0x10;

            int packetLength = Marshal.ReadInt32(dataPtr);
            ushort opcode = (ushort)Marshal.ReadInt16(dataPtr, 0x12);
            Volatile.Write(ref lastPacketLength, packetLength);
            Volatile.Write(ref lastOpcode, opcode);
            byte? key = TcPacketData.TryGetBaseKey(opcode, dispatcher->GameSessionRandom, dispatcher->LastPacketRandom,
                dispatcher->Key0, dispatcher->Key1, dispatcher->Key2, out byte decodedKey) ? decodedKey : null;
            var subscribers = NetworkMessage?.GetInvocationList();
            bool validLength = packetLength >= 0x20 && packetLength <= 0x10000;
            if (!validLength)
                Interlocked.Increment(ref rejectedPacketLengths);
            if (validLength && subscribers != null)
            {
                Interlocked.Increment(ref forwardedPackets);
                foreach (OnNetworkMessageDelegate d in subscribers)
                {
                    try
                    {
                        d.Invoke(
                            dataPtr + 0x20,
                            opcode,
                            0,
                            targetId,
                            NetworkMessageDirection.ZoneDown,
                            key,
                            packetLength - 0x20);
                    }
                    catch (Exception ex)
                    {
                        string header;
                        try
                        {
                            var data = new byte[32];
                            Marshal.Copy(dataPtr, data, 0, 32);
                            header = BitConverter.ToString(data);
                        }
                        catch (Exception)
                        {
                            header = "failed";
                        }

                        Log.Error(ex, "Exception on ProcessZonePacketDown hook. Header: " + header);
                    }
                }
            }

            this.processZonePacketDownHook.Original(dispatcher, targetId, dataPtr + 0x10);
        }

    }

}
