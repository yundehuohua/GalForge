namespace GalForge.Engines.Classic;

/// <summary>Adaptive ERINA alphabet, ordered from lightest to heaviest.
/// A negative link denotes a literal (ones' complement), or the escape symbol.</summary>
internal sealed class ErinaTree(bool freezeAtMax = false)
{
    private const int Root = 512, Escape = int.MinValue;
    private readonly record struct Item(int Link, int Weight);
    private readonly Item[] _items = new Item[Root + 1];
    private readonly ushort[] _parent = new ushort[Root];
    private int _first = Root;

    public int Read(EntisEriImageDecoder.GammaRuns bits, bool length = false)
    {
        if (_first < Root)
        {
            int slot = Root;
            do { slot = _items[slot].Link + bits.Bit(); } while (_items[slot].Link >= 0);
            var hit = _items[slot];
            if (!freezeAtMax || _items[Root].Weight < 16383)
            {
                _items[slot] = new(hit.Link, hit.Weight + 1);
                Update(slot);
                if (!freezeAtMax && _items[Root].Weight >= 16384) Rescale();
            }
            if (hit.Link != Escape) return ~hit.Link;
        }

        int value = length ? bits.Number() : bits.Octet();
        if (_first == 0)
        {
            // Large run alphabets reuse the least frequent non-escape leaf.
            int slot = _items[0].Link == Escape ? 1 : 0;
            Require(length && _items[slot].Link < 0, "Invalid ERINA escape.");
            _items[slot] = new(~value, _items[slot].Weight);
            return value;
        }
        int branch = _first;
        _first -= 2;
        _items[_first] = new(~value, 1);
        Set(_first + 1, branch == Root ? new(Escape, 1) : _items[branch]);
        Merge(branch, _first);
        Update(branch);
        return value;
    }

    private void Set(int at, Item item)
    {
        _items[at] = item;
        if (item.Link >= 0)
            _parent[item.Link] = _parent[item.Link + 1] = (ushort)at;
    }

    private void Merge(int at, int children) =>
        Set(at, new(children, _items[children].Weight + _items[children + 1].Weight));

    private void Update(int at)
    {
        while (at != Root)
        {
            var item = _items[at];
            int next = at;
            while (next + 1 < Root && _items[next + 1].Weight < item.Weight) next++;
            if (next != at)
            {
                Set(at, _items[next]);
                Set(next, item);
            }
            at = _parent[next];
            Merge(at, _items[at].Link);
        }
    }

    private void Rescale()
    {
        // Halved leaves stay in order. Merge the lightest pair and put its parent
        // before equal weights, preserving the bitstream's deterministic tie order.
        Span<Item> queue = stackalloc Item[257];
        int count = 0;
        for (int i = _first; i < Root; i++)
        {
            var node = _items[i];
            if (node.Link < 0) queue[count++] = new(node.Link, (node.Weight + 1) / 2);
        }
        for (int i = _first; i < Root; i += 2)
        {
            Set(i, queue[0]);
            Set(i + 1, queue[1]);
            var parent = new Item(i, queue[0].Weight + queue[1].Weight);
            queue[2..count].CopyTo(queue);
            count--;
            int pos = 0;
            while (pos < count - 1 && queue[pos].Weight < parent.Weight) pos++;
            queue[pos..(count - 1)].CopyTo(queue[(pos + 1)..]);
            queue[pos] = parent;
        }
        Set(Root, queue[0]);
    }
}
