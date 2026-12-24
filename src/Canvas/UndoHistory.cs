using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace InfiniDesktop.Canvas
{
    /// <summary>
    /// #72 (Phase 40): undo for arranging, one history per desktop (kept while the program runs). A step is a pair of
    /// actions (undo, redo) and a name for the menu ("Undo move"). Steps pushed within <see cref="MergeMs"/> of each other
    /// are one step: one gesture can report itself in parts (a zone moved, then the icons that went with it).
    /// Only layout changes: file operations go through Windows' own undo (Explorer's Ctrl+Z).
    /// </summary>
    internal sealed class UndoHistory
    {
        public const int Max = 50;
        public const long MergeMs = 250;

        /// <summary>Milliseconds; replaceable for tests.</summary>
        public Func<long> Clock = () => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        private sealed class Step
        {
            public string Name;
            public Action Undo, Redo;
            public long At;
        }

        private readonly List<Step> _undo = new List<Step>();
        private readonly List<Step> _redo = new List<Step>();

        public string UndoName => _undo.Count > 0 ? _undo[_undo.Count - 1].Name : null;
        public string RedoName => _redo.Count > 0 ? _redo[_redo.Count - 1].Name : null;
        public int Count => _undo.Count;

        public void Push(string name, Action undo, Action redo)
        {
            if (undo == null || redo == null) return;
            long now = Clock();
            _redo.Clear();
            if (_undo.Count > 0 && now - _undo[_undo.Count - 1].At <= MergeMs)
            {
                var last = _undo[_undo.Count - 1];
                Action u0 = last.Undo, r0 = last.Redo;
                last.Undo = () => { undo(); u0(); }; // the later part is undone first
                last.Redo = () => { r0(); redo(); };
                last.At = now;
                return;
            }
            _undo.Add(new Step { Name = name, Undo = undo, Redo = redo, At = now });
            if (_undo.Count > Max) _undo.RemoveAt(0);
        }

        /// <summary>Undoes the last step; false if there's none.</summary>
        public bool Undo()
        {
            if (_undo.Count == 0) return false;
            var s = _undo[_undo.Count - 1];
            _undo.RemoveAt(_undo.Count - 1);
            s.Undo();
            s.At = 0; // never merged with what's pushed next
            _redo.Add(s);
            return true;
        }

        public bool Redo()
        {
            if (_redo.Count == 0) return false;
            var s = _redo[_redo.Count - 1];
            _redo.RemoveAt(_redo.Count - 1);
            s.Redo();
            s.At = 0;
            _undo.Add(s);
            return true;
        }
    }
}
