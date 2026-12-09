using Helion.Audio.Sounds;
using Helion.Util;
using Helion.World.Sound;
using System.Collections.Generic;

namespace Helion.Audio;

public class WaitingSoundList : LinkedList<WaitingSound>
{
    private readonly Dictionary<ISoundSource, object> m_bySource = new(ReferenceEqualityComparer.Instance);

    public void AddTracked(LinkedListNode<WaitingSound> node)
    {
        AddLast(node);
        var src = node.ValueRef.SoundSource;
        if (src == null)
            return;

        if (!m_bySource.TryGetValue(src, out object? existing))
        {
            m_bySource[src] = node;
        }
        else if (existing is LinkedListNode<WaitingSound> single)
        {
            m_bySource[src] = new List<LinkedListNode<WaitingSound>>(2) { single, node };
        }
        else if (existing is List<LinkedListNode<WaitingSound>> list)
        {
            list.Add(node);
        }
    }

    public bool TryGetNodes(ISoundSource source, out LinkedListNode<WaitingSound>? single, out List<LinkedListNode<WaitingSound>>? list)
    {
        single = null;
        list = null;
        if (m_bySource.Count == 0 || !m_bySource.TryGetValue(source, out object? obj))
            return false;

        if (obj is LinkedListNode<WaitingSound> node)
        {
            single = node;
            return true;
        }

        if (obj is List<LinkedListNode<WaitingSound>> nodes && nodes.Count > 0)
        {
            list = nodes;
            return true;
        }

        return false;
    }

    private void Untrack(LinkedListNode<WaitingSound> node)
    {
        var src = node.ValueRef.SoundSource;
        if (src == null || !m_bySource.TryGetValue(src, out object? existing))
            return;

        if (ReferenceEquals(existing, node))
        {
            m_bySource.Remove(src);
        }
        else if (existing is List<LinkedListNode<WaitingSound>> list)
        {
            list.Remove(node);
            if (list.Count == 0)
                m_bySource.Remove(src);
            else if (list.Count == 1)
                m_bySource[src] = list[0];
        }
    }

    public void Free(LinkedListNode<WaitingSound> node, DataCache dataCache)
    {
        Untrack(node);
        Remove(node);
        dataCache.FreeWaitingSoundNode(node);
    }

    public void ClearSourceIndex() => m_bySource.Clear();
}
