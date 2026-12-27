using System;
using System.Collections.Generic;
using System.Threading;

namespace BotTheSpire.Net;

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) tracker managing <see cref="AsyncLocal{T}"/> active prompt
/// slots and open prompt lists for Harmony-hooked selection capture. Guarantees clean restoration on
/// exceptional exits, full <see cref="Clear"/> reset including AsyncLocal slots, and <c>isOpen</c>
/// validation on <see cref="ClaimFor"/>.
/// </summary>
public sealed class SelectionCaptureTracker<TPrompt> where TPrompt : class
{
    public sealed class CaptureScope
    {
        public TPrompt? Prompt;
        public TPrompt? Previous;
        public bool Created;
        public bool IsLocal;
        public bool Restored;
    }

    private readonly AsyncLocal<TPrompt?> _current = new AsyncLocal<TPrompt?>();
    private readonly List<TPrompt> _open = new List<TPrompt>();
    private readonly AsyncLocal<TPrompt?> _localCurrent = new AsyncLocal<TPrompt?>();
    private readonly List<TPrompt> _localOpen = new List<TPrompt>();

    public TPrompt? CurrentValue => _current.Value;
    public TPrompt? LocalCurrentValue => _localCurrent.Value;
    public int OpenCount => _open.Count;
    public int LocalOpenCount => _localOpen.Count;

    public TPrompt? GetActive(bool isLocal) => isLocal ? _localCurrent.Value : _current.Value;

    public CaptureScope Push(TPrompt prompt, bool created, bool isLocal)
    {
        AsyncLocal<TPrompt?> slot = isLocal ? _localCurrent : _current;
        var scope = new CaptureScope
        {
            Prompt = prompt,
            Previous = slot.Value,
            Created = created,
            IsLocal = isLocal,
            Restored = false,
        };
        slot.Value = prompt;
        return scope;
    }

    public void RegisterOpen(TPrompt prompt, bool isLocal, Func<TPrompt, bool> isOpen)
    {
        if (isLocal)
        {
            for (int i = _localOpen.Count - 1; i >= 0; i--)
            {
                if (!isOpen(_localOpen[i])) _localOpen.RemoveAt(i);
            }
            _localOpen.Add(prompt);
        }
        else
        {
            _open.Add(prompt);
        }
    }

    public void RestoreScope(CaptureScope? scope)
    {
        if (scope == null || scope.Restored) return;
        scope.Restored = true;
        if (scope.IsLocal)
        {
            _localCurrent.Value = scope.Previous;
        }
        else
        {
            _current.Value = scope.Previous;
        }
    }

    public void Clear()
    {
        _open.Clear();
        _localOpen.Clear();
        _current.Value = null;
        _localCurrent.Value = null;
    }

    /// <summary>Clears only captured local-human prompts (e.g. on room exit or game over).</summary>
    public void ClearLocal()
    {
        _localOpen.Clear();
        _localCurrent.Value = null;
    }

    /// <summary>Removes any stale local-human prompts that fail <paramref name="keepPrompt"/>.</summary>
    public int PruneStaleLocal(Func<TPrompt, bool> keepPrompt)
    {
        int removed = 0;
        for (int i = _localOpen.Count - 1; i >= 0; i--)
        {
            if (!keepPrompt(_localOpen[i]))
            {
                _localOpen.RemoveAt(i);
                removed++;
            }
        }
        return removed;
    }

    public TPrompt? PeekLocal(Func<TPrompt, bool> isOpen, Func<TPrompt, bool> matchesOwner)
    {
        for (int i = _localOpen.Count - 1; i >= 0; i--)
        {
            TPrompt item = _localOpen[i];
            if (!isOpen(item))
            {
                _localOpen.RemoveAt(i);
                continue;
            }
            if (matchesOwner(item))
            {
                return item;
            }
        }
        return null;
    }

    public TPrompt? ClaimFor(
        Func<TPrompt, bool> isOpen,
        Func<TPrompt, bool> isClaimed,
        Func<TPrompt, bool> matchesOwner,
        Action<TPrompt> markClaimed)
    {
        TPrompt? cur = _current.Value;
        if (cur != null && !isClaimed(cur) && isOpen(cur) && matchesOwner(cur))
        {
            markClaimed(cur);
            return cur;
        }
        for (int i = _open.Count - 1; i >= 0; i--)
        {
            TPrompt item = _open[i];
            if (!isOpen(item))
            {
                _open.RemoveAt(i);
                continue;
            }
            if (!isClaimed(item) && matchesOwner(item))
            {
                markClaimed(item);
                return item;
            }
        }
        return null;
    }

    public bool TryUpdateOpen(
        Func<TPrompt, bool> isOpen,
        Func<TPrompt, bool> matches,
        Action<TPrompt> update)
    {
        TPrompt? cur = _current.Value;
        if (cur != null && isOpen(cur) && matches(cur))
        {
            update(cur);
            return true;
        }
        for (int i = _open.Count - 1; i >= 0; i--)
        {
            TPrompt cand = _open[i];
            if (isOpen(cand) && matches(cand))
            {
                update(cand);
                return true;
            }
        }
        return false;
    }
}
