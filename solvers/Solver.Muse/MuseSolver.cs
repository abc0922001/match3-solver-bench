namespace Solver.Muse;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using OrbSolver.Contracts;

/// <summary>
/// Beam-search solver for the 5x6 OrbSolver benchmark.
/// Single-threaded, allocation-conscious, deterministic for a given Seed.
/// Strategy (80-point stop-loss, not last-20% tuning):
///  beam search over paths, scored by shield-satisfaction first, then
///  cascade value, plus a small clustering potential to keep set-up moves.
///  No unsafe, no NuGet, no static mutable cache, no Console I/O.
/// </summary>
public sealed class MuseSolver : IOrbSolver
{
    public string Name => "Muse Beam Solver";
    public string ModelTag => "MuseSpark-1.3";
    public ExecutionMode Mode => ExecutionMode.SingleThread;

    private static readonly sbyte[] Dr = { -1, 1, 0, 0, -1, -1, 1, 1 };
    private static readonly sbyte[] Dc = { 0, 0, -1, 1, -1, 1, -1, 1 };
    private static readonly byte[] ReverseDir = { 1, 0, 3, 2, 7, 6, 5, 4 };

    private struct Eval
    {
        public int Combos;
        public float Value;
        public int ShieldSatisfied;
        public int ShieldTotal;
        public bool AllShields;
    }

    private struct BeamNode : IComparable<BeamNode>
    {
        public int Slot;
        public int Start;
        public int Cursor;
        public int Len;
        public int PrevDir;
        public float BeamScore;
        public Eval EvalData;

        public int CompareTo(BeamNode other)
        {
            int c = other.BeamScore.CompareTo(BeamScore);
            if (c != 0) return c;
            c = other.EvalData.Value.CompareTo(EvalData.Value);
            if (c != 0) return c;
            return Slot.CompareTo(other.Slot);
        }
    }

    public SolveResult Solve(in BoardSnapshot board, in SolveOptions options, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        long timeBudget = options.TimeBudgetMs;
        if (timeBudget <= 0)
        {
            // No time: return first legal start, 0 moves.
            for (int i = 0; i < 30; i++)
            {
                if ((board.ObstacleMask & (1u << i)) == 0)
                    return new SolveResult(new CellCoord((byte)(i / 6), (byte)(i % 6)), Array.Empty<Direction>());
            }
            return new SolveResult(new CellCoord(0, 0), Array.Empty<Direction>());
        }

        long reserveMs = timeBudget <= 20 ? 5 : Math.Max(10, timeBudget / 10);
        long deadlineMs = timeBudget - reserveMs;
        if (deadlineMs < 1) deadlineMs = 1;

        int maxSteps = options.MaxSteps;
        if (maxSteps < 0) maxSteps = 0;

        // ---- initial board ----
        byte[] initial = new byte[30];
        var cells = board.Cells;
        int cellLen = cells.Length;
        for (int i = 0; i < 30; i++)
            initial[i] = i < cellLen ? (byte)cells[i] : (byte)0;
        uint obstacleMask = board.ObstacleMask;

        // ---- weights ----
        float[] weights = new float[7];
        for (int i = 0; i < 7; i++) weights[i] = 1.0f;
        var cw = options.ColorWeights;
        if (cw.Length > 0)
        {
            var ws = cw.Span;
            int n = Math.Min(7, ws.Length);
            for (int i = 0; i < n; i++) weights[i] = ws[i];
        }

        byte requiredMask = options.RequiredColorsMask;
        bool requiredFirstWaveOnly = options.RequiredColorsFirstWaveOnly;
        byte aoeMask = options.RequireAoeColorMask;
        uint puzzleMask = board.PuzzleMask;
        OrbType puzzleColor = board.PuzzleColor;

        // ---- valid starts ----
        int firstStart = -1;
        for (int i = 0; i < 30; i++)
        {
            if ((obstacleMask & (1u << i)) == 0) { firstStart = i; break; }
        }
        if (firstStart < 0)
            return new SolveResult(new CellCoord(0, 0), Array.Empty<Direction>());

        Eval initEval = Simulate(initial, weights, 0, requiredMask, requiredFirstWaveOnly, aoeMask, puzzleMask, puzzleColor);

        if (maxSteps == 0)
            return new SolveResult(new CellCoord((byte)(firstStart / 6), (byte)(firstStart % 6)), Array.Empty<Direction>());

        // ---- beam width ----
        int dirCount = options.AllowDiagonal ? 8 : 4;
        int beamWidth;
        if (timeBudget <= 100) beamWidth = 80;
        else if (timeBudget <= 300) beamWidth = 160;
        else if (timeBudget <= 1000) beamWidth = 280;
        else if (timeBudget <= 3000) beamWidth = 400;
        else beamWidth = 600;
        // Cap total work when MaxSteps is large.
        beamWidth = Math.Min(beamWidth, Math.Max(32, 20000 / Math.Max(1, maxSteps)));
        if (beamWidth < 32) beamWidth = 32;

        int maxCandidates = beamWidth * dirCount;
        byte[] boardPoolA = new byte[maxCandidates * 30];
        byte[] boardPoolB = new byte[maxCandidates * 30];
        byte[] movesPoolA = new byte[maxCandidates * Math.Max(1, maxSteps)];
        byte[] movesPoolB = new byte[maxCandidates * Math.Max(1, maxSteps)];

        byte[] boardPoolCur = boardPoolA;
        byte[] boardPoolNext = boardPoolB;
        byte[] movesPoolCur = movesPoolA;
        byte[] movesPoolNext = movesPoolB;

        BeamNode[] curNodes = new BeamNode[maxCandidates];
        BeamNode[] nextNodes = new BeamNode[maxCandidates];
        var seen = new HashSet<ulong>(maxCandidates * 2);

        uint rngState = (uint)options.Seed;
        rngState ^= 0x9E3779B9u;
        if (rngState == 0) rngState = 0x2545F491u;

        // ---- global best ----
        Eval bestEval = initEval;
        int bestLen = 0;
        int bestStart = firstStart;
        byte[] bestMoves = new byte[Math.Max(1, maxSteps)];

        // ---- initial beam: all valid starts, same board, different cursor ----
        int curCount = 0;
        for (int s = 0; s < 30; s++)
        {
            if ((obstacleMask & (1u << s)) != 0) continue;
            new Span<byte>(initial).CopyTo(new Span<byte>(boardPoolCur, curCount * 30, 30));
            float jitter = (NextUInt(ref rngState) % 1000) * 0.001f;
            float bs = BeamScore(initEval, initial, jitter);
            curNodes[curCount] = new BeamNode
            {
                Slot = curCount,
                Start = s,
                Cursor = s,
                Len = 0,
                PrevDir = -1,
                BeamScore = bs,
                EvalData = initEval
            };
            curCount++;
            if (curCount >= beamWidth) break;
        }

        // ---- beam search ----
        for (int depth = 0; depth < maxSteps; depth++)
        {
            if (sw.ElapsedMilliseconds >= deadlineMs || cancellationToken.IsCancellationRequested)
                break;
            if (curCount == 0) break;

            int nextCount = 0;
            bool timeUp = false;

            for (int pi = 0; pi < curCount && !timeUp; pi++)
            {
                BeamNode parent = curNodes[pi];
                int pr = parent.Cursor / 6;
                int pc = parent.Cursor % 6;

                for (int d = 0; d < dirCount; d++)
                {
                    if (parent.PrevDir >= 0 && d == ReverseDir[parent.PrevDir]) continue;
                    int nr = pr + Dr[d];
                    int nc = pc + Dc[d];
                    if (nr < 0 || nr >= 5 || nc < 0 || nc >= 6) continue;
                    int nIdx = nr * 6 + nc;
                    if ((obstacleMask & (1u << nIdx)) != 0) continue;
                    if (nextCount >= maxCandidates) break;

                    int slot = nextCount;
                    // copy board
                    new Span<byte>(boardPoolCur, parent.Slot * 30, 30)
                        .CopyTo(new Span<byte>(boardPoolNext, slot * 30, 30));
                    Span<byte> childBoard = new Span<byte>(boardPoolNext, slot * 30, 30);
                    // swap held orb with target
                    byte tmp = childBoard[parent.Cursor];
                    childBoard[parent.Cursor] = childBoard[nIdx];
                    childBoard[nIdx] = tmp;

                    // copy moves
                    if (parent.Len > 0)
                    {
                        new Span<byte>(movesPoolCur, parent.Slot * maxSteps, parent.Len)
                            .CopyTo(new Span<byte>(movesPoolNext, slot * maxSteps, parent.Len));
                    }
                    movesPoolNext[slot * maxSteps + parent.Len] = (byte)d;

                    Eval ev = Simulate(childBoard, weights, parent.Len + 1,
                        requiredMask, requiredFirstWaveOnly, aoeMask, puzzleMask, puzzleColor);
                    float jitter = (NextUInt(ref rngState) % 1000) * 0.001f;
                    float bs = BeamScore(ev, childBoard, jitter);

                    nextNodes[nextCount] = new BeamNode
                    {
                        Slot = slot,
                        Start = parent.Start,
                        Cursor = nIdx,
                        Len = parent.Len + 1,
                        PrevDir = d,
                        BeamScore = bs,
                        EvalData = ev
                    };
                    nextCount++;

                    if ((nextCount & 255) == 0 &&
                        (sw.ElapsedMilliseconds >= deadlineMs || cancellationToken.IsCancellationRequested))
                    {
                        timeUp = true;
                        break;
                    }
                }
            }

            if (nextCount == 0) break;

            Array.Sort(nextNodes, 0, nextCount);

            seen.Clear();
            int selected = 0;
            for (int i = 0; i < nextCount && selected < beamWidth; i++)
            {
                BeamNode node = nextNodes[i];
                ulong h = HashBoard(new Span<byte>(boardPoolNext, node.Slot * 30, 30), node.Cursor);
                if (!seen.Add(h)) continue;

                curNodes[selected] = node;
                selected++;

                if (CompareTrue(node.EvalData, bestEval) > 0)
                {
                    bestEval = node.EvalData;
                    bestLen = node.Len;
                    bestStart = node.Start;
                    if (node.Len > 0)
                        new Span<byte>(movesPoolNext, node.Slot * maxSteps, node.Len)
                            .CopyTo(new Span<byte>(bestMoves, 0, node.Len));
                }
            }

            // swap pools for next depth
            byte[] tb = boardPoolCur; boardPoolCur = boardPoolNext; boardPoolNext = tb;
            byte[] tm = movesPoolCur; movesPoolCur = movesPoolNext; movesPoolNext = tm;
            curCount = selected;
            if (curCount == 0) break;
            if (timeUp) break;
        }

        // ---- final greedy extension from best path (cheap, only if time remains) ----
        if (bestLen < maxSteps && sw.ElapsedMilliseconds < deadlineMs && !cancellationToken.IsCancellationRequested)
        {
            // Replay best path to get board + cursor.
            byte[] curBoard = new byte[30];
            Array.Copy(initial, curBoard, 30);
            int cursor = bestStart;
            for (int i = 0; i < bestLen; i++)
            {
                int d = bestMoves[i];
                int nr = cursor / 6 + Dr[d];
                int nc = cursor % 6 + Dc[d];
                int nIdx = nr * 6 + nc;
                byte t = curBoard[cursor];
                curBoard[cursor] = curBoard[nIdx];
                curBoard[nIdx] = t;
                cursor = nIdx;
            }
            int prevDir = bestLen > 0 ? bestMoves[bestLen - 1] : -1;
            while (bestLen < maxSteps)
            {
                if (sw.ElapsedMilliseconds >= deadlineMs || cancellationToken.IsCancellationRequested) break;
                Eval curEval = bestEval;
                int bestDir = -1;
                int bestNext = -1;
                byte[]? bestBoardTry = null;
                int cr = cursor / 6;
                int cc = cursor % 6;
                for (int d = 0; d < dirCount; d++)
                {
                    if (prevDir >= 0 && d == ReverseDir[prevDir]) continue;
                    int nr = cr + Dr[d];
                    int nc = cc + Dc[d];
                    if (nr < 0 || nr >= 5 || nc < 0 || nc >= 6) continue;
                    int nIdx = nr * 6 + nc;
                    if ((obstacleMask & (1u << nIdx)) != 0) continue;
                    byte[] trial = new byte[30];
                    Array.Copy(curBoard, trial, 30);
                    byte t = trial[cursor];
                    trial[cursor] = trial[nIdx];
                    trial[nIdx] = t;
                    Eval ev = Simulate(trial, weights, bestLen + 1,
                        requiredMask, requiredFirstWaveOnly, aoeMask, puzzleMask, puzzleColor);
                    if (CompareTrue(ev, curEval) > 0)
                    {
                        curEval = ev;
                        bestDir = d;
                        bestNext = nIdx;
                        bestBoardTry = trial;
                    }
                }
                if (bestDir < 0) break;
                bestMoves[bestLen] = (byte)bestDir;
                bestLen++;
                bestEval = curEval;
                curBoard = bestBoardTry!;
                cursor = bestNext;
                prevDir = bestDir;
            }
        }

        var startCoord = new CellCoord((byte)(bestStart / 6), (byte)(bestStart % 6));
        if (bestLen == 0)
            return new SolveResult(startCoord, Array.Empty<Direction>());
        Direction[] moves = new Direction[bestLen];
        for (int i = 0; i < bestLen; i++) moves[i] = (Direction)bestMoves[i];
        return new SolveResult(startCoord, moves);
    }

    private static float BeamScore(Eval ev, ReadOnlySpan<byte> board, float jitter)
    {
        float s = ev.Value + Potential(board) * 2.0f + jitter;
        if (ev.AllShields) s += 10000f;
        s += ev.ShieldSatisfied * 1000f;
        return s;
    }

    private static int CompareTrue(Eval a, Eval b)
    {
        if (a.AllShields != b.AllShields) return a.AllShields ? 1 : -1;
        if (a.ShieldSatisfied != b.ShieldSatisfied) return a.ShieldSatisfied.CompareTo(b.ShieldSatisfied);
        return a.Value.CompareTo(b.Value);
    }

    private static int Potential(ReadOnlySpan<byte> b)
    {
        int p = 0;
        for (int r = 0; r < 5; r++)
        {
            for (int c = 0; c < 6; c++)
            {
                byte v = b[r * 6 + c];
                if (v == 0) continue;
                if (c + 1 < 6 && b[r * 6 + c + 1] == v) p++;
                if (r + 1 < 5 && b[(r + 1) * 6 + c] == v) p++;
            }
        }
        return p;
    }

    private static ulong HashBoard(ReadOnlySpan<byte> b, int cursor)
    {
        ulong h = 1469598103934665603UL;
        for (int i = 0; i < 30; i++)
        {
            h ^= b[i];
            h *= 1099511628211UL;
        }
        h ^= (ulong)(cursor + 1) * 0x9E3779B97F4A7C15UL;
        return h;
    }

    private static uint NextUInt(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    private static Eval Simulate(
        ReadOnlySpan<byte> board,
        ReadOnlySpan<float> weights,
        int steps,
        byte requiredMask,
        bool requiredFirstWaveOnly,
        byte aoeMask,
        uint puzzleMask,
        OrbType puzzleColor)
    {
        Span<byte> work = stackalloc byte[30];
        board.CopyTo(work);
        Span<int> elim = stackalloc int[7];
        elim.Clear();
        Span<byte> matched = stackalloc byte[30];
        Span<int> queue = stackalloc int[30];

        int combos = 0;
        int firstWaveMask = 0;
        int aoeOut = 0;
        bool puzzleOk = false;
        bool isFirstWave = true;

        for (int wave = 0; wave < 12; wave++)
        {
            matched.Clear();
            uint matchedMask = 0;

            // Horizontal runs
            for (int r = 0; r < 5; r++)
            {
                int baseIdx = r * 6;
                int c = 0;
                while (c < 6)
                {
                    byte colr = work[baseIdx + c];
                    if (colr == 0) { c++; continue; }
                    int c2 = c + 1;
                    while (c2 < 6 && work[baseIdx + c2] == colr) c2++;
                    if (c2 - c >= 3)
                    {
                        for (int k = c; k < c2; k++)
                        {
                            matched[baseIdx + k] = 1;
                            matchedMask |= 1u << (baseIdx + k);
                        }
                    }
                    c = c2;
                }
            }
            // Vertical runs
            for (int col = 0; col < 6; col++)
            {
                int r = 0;
                while (r < 5)
                {
                    byte colr = work[r * 6 + col];
                    if (colr == 0) { r++; continue; }
                    int r2 = r + 1;
                    while (r2 < 5 && work[r2 * 6 + col] == colr) r2++;
                    if (r2 - r >= 3)
                    {
                        for (int k = r; k < r2; k++)
                        {
                            matched[k * 6 + col] = 1;
                            matchedMask |= 1u << (k * 6 + col);
                        }
                    }
                    r = r2;
                }
            }

            if (matchedMask == 0) break;

            uint visited = 0;
            while (true)
            {
                int start = -1;
                for (int i = 0; i < 30; i++)
                {
                    if (matched[i] == 1 && (visited & (1u << i)) == 0) { start = i; break; }
                }
                if (start < 0) break;

                byte gc = work[start];
                int qh = 0, qt = 0;
                queue[qt++] = start;
                visited |= 1u << start;
                uint groupMask = 0;
                int groupSize = 0;
                while (qh < qt)
                {
                    int cur = queue[qh++];
                    groupMask |= 1u << cur;
                    groupSize++;
                    int cr = cur / 6;
                    int cc = cur % 6;
                    if (cr > 0)
                    {
                        int nb = cur - 6;
                        if (matched[nb] == 1 && work[nb] == gc && (visited & (1u << nb)) == 0)
                        { visited |= 1u << nb; queue[qt++] = nb; }
                    }
                    if (cr < 4)
                    {
                        int nb = cur + 6;
                        if (matched[nb] == 1 && work[nb] == gc && (visited & (1u << nb)) == 0)
                        { visited |= 1u << nb; queue[qt++] = nb; }
                    }
                    if (cc > 0)
                    {
                        int nb = cur - 1;
                        if (matched[nb] == 1 && work[nb] == gc && (visited & (1u << nb)) == 0)
                        { visited |= 1u << nb; queue[qt++] = nb; }
                    }
                    if (cc < 5)
                    {
                        int nb = cur + 1;
                        if (matched[nb] == 1 && work[nb] == gc && (visited & (1u << nb)) == 0)
                        { visited |= 1u << nb; queue[qt++] = nb; }
                    }
                }

                combos++;
                elim[gc] += groupSize;
                if (groupSize >= 5) aoeOut |= 1 << gc;
                if (isFirstWave)
                {
                    firstWaveMask |= 1 << gc;
                    if (puzzleMask != 0 && groupMask == puzzleMask &&
                        (puzzleColor == OrbType.Empty || (byte)puzzleColor == gc))
                        puzzleOk = true;
                }
            }

            // Clear + gravity (no skyfall)
            for (int i = 0; i < 30; i++)
                if (matched[i] == 1) work[i] = 0;
            for (int col = 0; col < 6; col++)
            {
                int write = 4;
                for (int r = 4; r >= 0; r--)
                {
                    byte cellVal = work[r * 6 + col];
                    if (cellVal != 0)
                    {
                        work[write * 6 + col] = cellVal;
                        if (write != r) work[r * 6 + col] = 0;
                        write--;
                    }
                }
                for (int r = write; r >= 0; r--) work[r * 6 + col] = 0;
            }
            isFirstWave = false;
        }

        float scoreV = combos * 100f - steps * 0.5f;
        for (int c = 1; c <= 6; c++)
            if (elim[c] != 0) scoreV += elim[c] * weights[c] * 10f;

        int shieldTotal = 0;
        int shieldSat = 0;
        for (int c = 1; c <= 6; c++)
        {
            int bit = 1 << c;
            if ((requiredMask & bit) != 0)
            {
                shieldTotal++;
                bool sat = requiredFirstWaveOnly ? ((firstWaveMask & bit) != 0) : (elim[c] > 0);
                if (sat) shieldSat++;
            }
            if ((aoeMask & bit) != 0)
            {
                shieldTotal++;
                if ((aoeOut & bit) != 0) shieldSat++;
            }
        }
        if (puzzleMask != 0)
        {
            shieldTotal++;
            if (puzzleOk) shieldSat++;
        }

        return new Eval
        {
            Combos = combos,
            Value = scoreV,
            ShieldSatisfied = shieldSat,
            ShieldTotal = shieldTotal,
            AllShields = shieldTotal == 0 || shieldSat == shieldTotal
        };
    }
}
