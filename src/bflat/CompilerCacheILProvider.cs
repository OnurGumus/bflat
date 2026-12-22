// The C# compiler keeps some objects in hidden static fields and makes them the
// first time the code runs: the one delegate of a lambda that captures nothing,
// or of a static method used as a delegate, and the array behind some constant
// ReadOnlySpans:
//
//     ldsfld <>c.<>9__0_0
//     dup
//     brtrue.s done
//     pop
//                              <- call System.Runtime.CompilerCache.NextObject()
//     ldsfld <>c.<>9
//     ldftn <>c.<Main>b__0_0
//     newobj Func<int, int>
//     dup
//     stsfld <>c.<>9__0_0
//     done:
//
// zerocore can send new objects to an arena that is freed later. The hidden
// field would then point at freed memory, and the program can't see the field.
// So zerocore has a method that sends the next object to the heap, where it
// lasts as long as the field, and this puts a call to it where such an object
// is about to be made. With a core library that doesn't have the method,
// nothing changes.
//
// The code compiled to LLVM bitcode doesn't come through here: zero-csharp's
// zero-bitcode does the same to the assemblies.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using Internal.IL;
using Internal.TypeSystem;

sealed class CompilerCacheILProvider : ILProvider
{
    // Not a token of any assembly: MemberRef rows are far fewer.
    const int NextObjectToken = 0x0AFFFFFF;

    readonly ILProvider _inner;
    readonly MethodDesc _nextObject;
    // By method; null for one that has no such code.
    readonly ConcurrentDictionary<MethodDesc, MethodIL> _changed = new();

    CompilerCacheILProvider(ILProvider inner, MethodDesc nextObject)
    {
        _inner = inner;
        _nextObject = nextObject;
    }

    public static ILProvider Create(ILProvider inner, ModuleDesc systemModule)
    {
        var compilerCache = systemModule.GetType("System.Runtime", "CompilerCache", NotFoundBehavior.ReturnNull) as MetadataType;
        MethodDesc nextObject = compilerCache?.GetMethod("NextObject", null);
        return nextObject == null ? inner : new CompilerCacheILProvider(inner, nextObject);
    }

    public override MethodIL GetMethodIL(MethodDesc method)
    {
        MethodIL il = _inner.GetMethodIL(method);
        // What an instantiation of a generic method shares with the others.
        MethodIL definition = il?.GetMethodILDefinition();
        if (definition is not EcmaMethodIL)
            return il;
        MethodIL changed = _changed.GetOrAdd(definition.OwningMethod, static (_, state) => Change(state.definition, state._nextObject),
            (definition, _nextObject));
        if (changed == null)
            return il;
        return ReferenceEquals(definition, il) ? changed : new InstantiatedMethodIL(method, changed);
    }

    struct Instruction
    {
        public int Offset, Size;  // in the original code
        public int NewOffset, NewSize;
        public ILOpcode Opcode;
        public bool CallBefore;
    }

    static MethodIL Change(MethodIL original, MethodDesc nextObject)
    {
        // Static constructors make their objects on the heap already, and ILC
        // can run them at build time only without the call. But not one that
        // opens a scope of its own.
        if (original.OwningMethod.IsStaticConstructor && !OpensScope(original))
            return null;
        byte[] code = original.GetILBytes();
        // Most methods have no such field, and needn't be read any further.
        if (code.AsSpan().IndexOf((byte)ILOpcode.stsfld) < 0)
            return null;

        List<Instruction> list = Read(code);
        var instructions = list.ToArray();
        bool any = false;
        for (int i = 0; i + 4 < instructions.Length; i++)
        {
            // ldsfld; dup; brtrue; pop, or ldsfld; brtrue when nothing uses
            // the object (Func<int, int> unused = Method;).
            if (instructions[i].Opcode != ILOpcode.ldsfld)
                continue;
            bool used = instructions[i + 1].Opcode == ILOpcode.dup;
            int branch = used ? i + 2 : i + 1;
            int first = used ? i + 4 : i + 2;
            if (instructions[branch].Opcode is not (ILOpcode.brtrue or ILOpcode.brtrue_s)
                || (used && instructions[branch + 1].Opcode != ILOpcode.pop))
                continue;
            int field = Token(code, instructions[i]);
            if (original.GetObject(field, NotFoundBehavior.ReturnNull) is not FieldDesc cache || !IsCompilerCache(cache))
                continue;
            // The store isn't always the last thing before the target: in
            // b ? x => 1 : x => 2, the first one's is where both end.
            // Unused ones at the end of an endless loop go back to its start.
            int done = Find(instructions, Target(code, instructions[branch]));
            if (done < first)
                done = instructions.Length;
            for (int store = first; store < done; store++)
            {
                if (instructions[store].Opcode != ILOpcode.stsfld || Token(code, instructions[store]) != field)
                    continue;
                instructions[first].CallBefore = any = true;
                break;
            }
        }
        return any ? new ChangedIL(original, code, instructions, nextObject) : null;
    }

    // Names C# code can't have: <>c and <>c__1`1 (lambdas), <>O and
    // <Method>O__1_0`1 (static methods), <PrivateImplementationDetails>
    // (arrays). Not a file-local type's <File>F0123__Name: its fields are the
    // program's.
    static bool IsCompilerCache(FieldDesc field)
    {
        if (field.OwningType.GetTypeDefinition() is not MetadataType owner)
            return false;
        string type = owner.Name;
        return type.StartsWith("<>", StringComparison.Ordinal) || type == "<PrivateImplementationDetails>"
            || (type.StartsWith('<') && type.Contains(">O__", StringComparison.Ordinal));
    }

    // Arena.ObjectScope, Temporary.Scope: using keeps it in a local.
    static bool OpensScope(MethodIL il)
    {
        foreach (LocalVariableDefinition local in il.GetLocals())
            if (local.Type.GetTypeDefinition() is MetadataType type && type.Name.EndsWith("Scope", StringComparison.Ordinal))
                return true;
        return false;
    }

    static List<Instruction> Read(byte[] code)
    {
        var result = new List<Instruction>();
        for (int offset = 0; offset < code.Length;)
        {
            var opcode = (ILOpcode)code[offset];
            if (opcode == ILOpcode.prefix1)
                opcode = (ILOpcode)(0x100 + code[offset + 1]);
            int size = opcode == ILOpcode.switch_
                ? 5 + 4 * BitConverter.ToInt32(code, offset + 1)
                : ILOpcodeHelper.GetSize(opcode);
            result.Add(new Instruction { Offset = offset, Size = size, NewSize = size, Opcode = opcode });
            offset += size;
        }
        return result;
    }

    static int Token(byte[] code, in Instruction i) => BitConverter.ToInt32(code, i.Offset + 1);

    static bool IsShortBranch(ILOpcode opcode)
        => (opcode >= ILOpcode.br_s && opcode <= ILOpcode.blt_un_s) || opcode == ILOpcode.leave_s;

    static bool IsLongBranch(ILOpcode opcode)
        => (opcode >= ILOpcode.br && opcode <= ILOpcode.blt_un) || opcode == ILOpcode.leave;

    static int Target(byte[] code, in Instruction i)
        => i.Offset + i.Size + (IsShortBranch(i.Opcode) ? (sbyte)code[i.Offset + 1] : BitConverter.ToInt32(code, i.Offset + 1));

    // The instruction at an offset of the original code, or the number of
    // instructions for its end.
    static int Find(Instruction[] instructions, int offset)
    {
        int low = 0, high = instructions.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (instructions[middle].Offset < offset)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    sealed class ChangedIL : MethodIL
    {
        const int CallSize = 5;

        readonly MethodIL _original;
        readonly MethodDesc _nextObject;
        readonly Instruction[] _instructions;
        readonly byte[] _code;

        public ChangedIL(MethodIL original, byte[] code, Instruction[] instructions, MethodDesc nextObject)
        {
            _original = original;
            _nextObject = nextObject;
            _instructions = instructions;

            // A short branch that no longer reaches becomes a long one, which
            // can move others apart in turn.
            bool grew;
            int length;
            do
            {
                grew = false;
                length = 0;
                for (int i = 0; i < instructions.Length; i++)
                {
                    instructions[i].NewOffset = length;
                    length += instructions[i].NewSize + (instructions[i].CallBefore ? CallSize : 0);
                }
                _length = length;
                foreach (ref Instruction i in instructions.AsSpan())
                {
                    if (!IsShortBranch(i.Opcode) || i.NewSize != i.Size)
                        continue;
                    int distance = NewOffset(Target(code, i)) - End(i);
                    if (distance != (sbyte)distance)
                    {
                        i.NewSize = 5;
                        grew = true;
                    }
                }
            } while (grew);

            _code = new byte[length];
            foreach (ref readonly Instruction i in instructions.AsSpan())
            {
                Span<byte> to = _code.AsSpan(i.NewOffset);
                if (i.CallBefore)
                {
                    to[0] = (byte)ILOpcode.call;
                    BitConverter.TryWriteBytes(to[1..], NextObjectToken);
                    to = to[CallSize..];
                }
                code.AsSpan(i.Offset, i.Size).CopyTo(to);
                if (IsShortBranch(i.Opcode) || IsLongBranch(i.Opcode))
                {
                    int distance = NewOffset(Target(code, i)) - End(i);
                    if (IsShortBranch(i.Opcode) && i.NewSize == i.Size)
                    {
                        to[1] = (byte)(sbyte)distance;
                    }
                    else
                    {
                        to[0] = (byte)Long(i.Opcode);
                        BitConverter.TryWriteBytes(to[1..], distance);
                    }
                }
                else if (i.Opcode == ILOpcode.switch_)
                {
                    for (int at = 5; at < i.Size; at += 4)
                        BitConverter.TryWriteBytes(to[at..], NewOffset(i.Offset + i.Size + BitConverter.ToInt32(code, i.Offset + at)) - End(i));
                }
            }
        }

        readonly int _length;

        static ILOpcode Long(ILOpcode opcode)
            => opcode == ILOpcode.leave_s ? ILOpcode.leave
                : IsShortBranch(opcode) ? opcode + (ILOpcode.br - ILOpcode.br_s) : opcode;

        static int End(in Instruction i) => i.NewOffset + i.NewSize + (i.CallBefore ? CallSize : 0);

        int NewOffset(int offset)
        {
            int i = Find(_instructions, offset);
            return i == _instructions.Length ? _length : _instructions[i].NewOffset;
        }

        public override MethodDesc OwningMethod => _original.OwningMethod;
        public override int MaxStack => _original.MaxStack;
        public override bool IsInitLocals => _original.IsInitLocals;
        public override byte[] GetILBytes() => _code;
        public override LocalVariableDefinition[] GetLocals() => _original.GetLocals();

        public override object GetObject(int token, NotFoundBehavior notFoundBehavior)
            => token == NextObjectToken ? _nextObject : _original.GetObject(token, notFoundBehavior);

        public override ILExceptionRegion[] GetExceptionRegions()
        {
            var regions = (ILExceptionRegion[])_original.GetExceptionRegions().Clone();
            foreach (ref ILExceptionRegion r in regions.AsSpan())
            {
                int start = NewOffset(r.TryOffset), handler = NewOffset(r.HandlerOffset);
                r = new ILExceptionRegion(r.Kind, start, NewOffset(r.TryOffset + r.TryLength) - start,
                    handler, NewOffset(r.HandlerOffset + r.HandlerLength) - handler, r.ClassToken,
                    r.Kind == ILExceptionRegionKind.Filter ? NewOffset(r.FilterOffset) : r.FilterOffset);
            }
            return regions;
        }

        public override MethodDebugInformation GetDebugInfo() => new DebugInfo(this, _original.GetDebugInfo());

        // Line numbers go with the code they belong to.
        sealed class DebugInfo(ChangedIL il, MethodDebugInformation original) : MethodDebugInformation
        {
            public override bool IsStateMachineMoveNextMethod => original.IsStateMachineMoveNextMethod;
            public override IEnumerable<string> GetParameterNames() => original.GetParameterNames();
            public override IEnumerable<ILLocalVariable> GetLocalVariables() => original.GetLocalVariables();

            public override IEnumerable<ILSequencePoint> GetSequencePoints()
            {
                foreach (ILSequencePoint point in original.GetSequencePoints())
                    yield return new ILSequencePoint(il.NewOffset(point.Offset), point.Document, point.LineNumber);
            }
        }
    }
}
