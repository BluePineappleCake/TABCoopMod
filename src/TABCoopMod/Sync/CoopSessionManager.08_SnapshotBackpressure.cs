using System;
using System.Collections.Generic;
using TABCoopMod.Networking;

namespace TABCoopMod.Sync
{
    public static partial class CoopSessionManager
    {
        private const long SnapshotTxPendingHighWaterBytes = 512 * 1024;
        private const int SnapshotChunksPerPeerPerFrame = 8;
        private const int MaxSnapshotChunkCount = (int.MaxValue / ChunkSizeBytes) + 1;
        private const int MaxUnheadedSnapshotChunks = 64;
        private static readonly Dictionary<byte, int> _nextSnapshotChunkByPeer = new Dictionary<byte, int>();

        private static bool IsValidSnapshotHeader(int saveBytes, int expectedChunks)
        {
            if (saveBytes <= 0 || expectedChunks <= 0 || expectedChunks > MaxSnapshotChunkCount)
                return false;

            long requiredChunks = ((long)saveBytes + ChunkSizeBytes - 1) / ChunkSizeBytes;
            return expectedChunks == requiredChunks;
        }

        private static bool IsValidSnapshotChunk(int chunkIndex, int length, int saveBytes, int expectedChunks)
        {
            if (!IsValidSnapshotHeader(saveBytes, expectedChunks)
                || chunkIndex < 0 || chunkIndex >= expectedChunks
                || length <= 0 || length > ChunkSizeBytes)
                return false;

            long offset = (long)chunkIndex * ChunkSizeBytes;
            int expectedLength = (int)Math.Min(ChunkSizeBytes, saveBytes - offset);
            return expectedLength > 0 && length == expectedLength;
        }

        private static void PruneInvalidBufferedSnapshotChunks()
        {
            if (_incomingChunks.Count == 0) return;

            var invalid = new List<int>();
            foreach (var entry in _incomingChunks)
            {
                if (entry.Value == null
                    || !IsValidSnapshotChunk(entry.Key, entry.Value.Length, _expectedSaveBytes, _expectedChunks))
                    invalid.Add(entry.Key);
            }

            foreach (int chunkIndex in invalid)
            {
                if (_incomingChunks.TryGetValue(chunkIndex, out var chunk) && chunk != null)
                    _clientReceivedSnapshotBytes = Math.Max(0, _clientReceivedSnapshotBytes - chunk.Length);
                _incomingChunks.Remove(chunkIndex);
            }

            if (invalid.Count > 0)
                _clientRxLastSampleBytes = Math.Min(_clientRxLastSampleBytes, _clientReceivedSnapshotBytes);
        }

        private static void PumpHostSnapshotChunkQueue()
        {
            if (Transport == null || !Transport.IsHost || !_awaitingClientSnapshotAck
                || _activeSnapshotSavBytes == null || _activeSnapshotTotalChunks <= 0)
                return;

            var diagnostics = Transport as ITransportDiagnostics;
            foreach (var peer in GetEffectivePeers())
            {
                byte peerId = peer.PlayerId;
                if (peerId == 1 || _clientSnapshotAckPeers.Contains(peerId))
                    continue;

                if (!_nextSnapshotChunkByPeer.TryGetValue(peerId, out int nextChunk))
                    nextChunk = 0;
                if (nextChunk >= _activeSnapshotTotalChunks)
                    continue;

                long pendingBytes = 0;
                bool hasPendingBytes = diagnostics != null
                    && diagnostics.TryGetPeerOutboundBulkPendingBytes(peerId, out pendingBytes);
                pendingBytes = hasPendingBytes ? Math.Max(0L, pendingBytes) : 0L;
                int maxChunksThisFrame = hasPendingBytes ? SnapshotChunksPerPeerPerFrame : 1;
                int queuedThisFrame = 0;

                while (nextChunk < _activeSnapshotTotalChunks && queuedThisFrame < maxChunksThisFrame)
                {
                    int offset = nextChunk * ChunkSizeBytes;
                    int length = Math.Min(ChunkSizeBytes, _activeSnapshotSavBytes.Length - offset);
                    if (length <= 0 || (hasPendingBytes && pendingBytes > 0
                        && pendingBytes + length > SnapshotTxPendingHighWaterBytes))
                        break;

                    int chunkIndex = nextChunk;
                    byte[] snapshot = _activeSnapshotSavBytes;
                    Transport.SendToPeer(peerId, SendChannel.ReliableOrdered, PacketType.SnapshotChunk, w =>
                    {
                        w.Write(chunkIndex);
                        w.Write(length);
                        w.Write(snapshot, offset, length);
                    });

                    nextChunk++;
                    queuedThisFrame++;
                    if (hasPendingBytes)
                        pendingBytes += length;
                }

                _nextSnapshotChunkByPeer[peerId] = nextChunk;
            }
        }
    }
}
