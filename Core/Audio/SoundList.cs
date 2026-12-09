using Helion.Util;
using System.Collections.Generic;

namespace Helion.Audio;

public class SoundList
{
    public IAudioSource? Head;
    public int Count;
    private readonly Dictionary<object, int> m_sourceCounts = new(ReferenceEqualityComparer.Instance);

    public bool ContainsSource(object source) => m_sourceCounts.Count > 0 && m_sourceCounts.ContainsKey(source);

    public void Add(IAudioSource audio)
    {
        Count++;
        var src = audio.AudioDataRef().SoundSource;
        if (src != null)
        {
            m_sourceCounts.TryGetValue(src, out int c);
            m_sourceCounts[src] = c + 1;
        }
        if (Head == null)
        {
            Head = audio;
            return;
        }

        audio.Next = Head;
        Head.Previous = audio;
        Head = audio;
    }

    public void Remove(IAudioSource node) => RemoveAndFree(node, null);

    public void RemoveAndFree(IAudioSource node, DataCache? dataCache)
    {
        Count--;
        var src = node.AudioDataRef().SoundSource;
        if (src != null && m_sourceCounts.TryGetValue(src, out int c))
        {
            if (c <= 1)
                m_sourceCounts.Remove(src);
            else
                m_sourceCounts[src] = c - 1;
        }
        if (node == Head)
        {
            Head = node.Next;
            if (Head != null)
                Head.Previous = null;
            node.Next = null;
            node.Previous = null;
            dataCache?.FreeAudioSource(node);
            return;
        }

        if (node.Next != null)
            node.Next.Previous = node.Previous;
        if (node.Previous != null)
            node.Previous.Next = node.Next;

        node.Next = null;
        node.Previous = null;
        dataCache?.FreeAudioSource(node);
    }

    public LinkedList<IAudioSource> ToLinkedList()
    {
        var list = new LinkedList<IAudioSource>();
        var node = Head;
        while (node != null)
        {
            list.AddFirst(node);
            node = node.Next;
        }
        return list;
    }
}
