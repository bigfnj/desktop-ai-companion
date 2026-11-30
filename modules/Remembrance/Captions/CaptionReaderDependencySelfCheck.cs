using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace DesktopAICompanion.RemembranceModule
{
    // Inspect the loaded module, including generated methods, rather than guessing a call's owner from its spelling.
    internal static class CaptionReaderDependencySelfCheck
    {
        private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                              BindingFlags.Static | BindingFlags.DeclaredOnly;
        private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null)).ToDictionary(op => op.Value);

        internal static void Run(Action<string, bool> check)
        {
            Assembly assembly = typeof(CaptionReaderDependencySelfCheck).Assembly;
            Type[] readers = assembly.GetTypes().Where(type => type.Namespace == typeof(CaptionReader.ICaptionSource).Namespace).ToArray();
            var outside = OutsideReferences(readers);
            check("captions reader: compiled members and types stay within the two reviewed reader files" +
                  (outside.Count == 0 ? "" : ": " + string.Join(", ", outside)),
                  readers.Contains(typeof(CaptionReader.TeamsCaptionSource)) && readers.Contains(typeof(CaptionReader.CaptionRead)) &&
                  outside.Count == 0);

            var fixture = OutsideReferences(new[] { typeof(FixtureReader) });
            check("captions reader: compiled references identify a generic formatting extension and a using declaration by their real types",
                fixture.SetEquals(new[] { typeof(CaptionDependencyFixtureExtensions).FullName, typeof(CaptionDependencyFixtureScope).FullName }));
        }

        private static SortedSet<string> OutsideReferences(Type[] roots)
        {
            var allowed = new HashSet<Type>(roots);
            var outside = new SortedSet<string>(StringComparer.Ordinal);
            Assembly assembly = roots[0].Assembly;
            void TypeReference(Type type)
            {
                if (type == null || type.IsGenericParameter) return;
                if (type.HasElementType) { TypeReference(type.GetElementType()); return; }
                if (type.IsGenericType)
                {
                    foreach (Type argument in type.GetGenericArguments()) TypeReference(argument);
                    type = type.GetGenericTypeDefinition();
                }
                if (type.Assembly == assembly && !allowed.Contains(type)) outside.Add(type.FullName);
            }

            foreach (Type owner in roots)
            {
                TypeReference(owner.BaseType);
                foreach (Type contract in owner.GetInterfaces()) TypeReference(contract);
                foreach (FieldInfo field in owner.GetFields(Declared)) TypeReference(field.FieldType);
                foreach (Type parameter in owner.GetGenericArguments().Where(t => t.IsGenericParameter))
                    foreach (Type bound in parameter.GetGenericParameterConstraints()) TypeReference(bound);
                foreach (MethodBase method in owner.GetMethods(Declared).Cast<MethodBase>().Concat(owner.GetConstructors(Declared)))
                {
                    if (method is MethodInfo function) TypeReference(function.ReturnType);
                    foreach (ParameterInfo parameter in method.GetParameters()) TypeReference(parameter.ParameterType);
                    if (method.IsGenericMethod)
                        foreach (Type parameter in method.GetGenericArguments())
                            foreach (Type bound in parameter.GetGenericParameterConstraints()) TypeReference(bound);
                    MethodBody body = method.GetMethodBody();
                    if (body == null) continue;
                    foreach (LocalVariableInfo local in body.LocalVariables) TypeReference(local.LocalType);
                    foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
                        if (clause.Flags == ExceptionHandlingClauseOptions.Clause) TypeReference(clause.CatchType);
                    foreach (MemberInfo member in ReferencedMembers(method, body))
                    {
                        if (member is Type type) TypeReference(type);
                        else TypeReference(member.DeclaringType);
                        if (member is MethodInfo target && target.IsGenericMethod)
                            foreach (Type argument in target.GetGenericArguments()) TypeReference(argument);
                    }
                }
            }
            return outside;
        }

        private static IEnumerable<MemberInfo> ReferencedMembers(MethodBase method, MethodBody body)
        {
            byte[] il = body.GetILAsByteArray();
            Type[] ownerArgs = method.DeclaringType.GetGenericArguments();
            Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;
            for (int offset = 0; offset < il.Length;)
            {
                short value = il[offset++];
                if (value == 0xfe) value = unchecked((short)(0xfe00 | il[offset++]));
                switch (Codes[value].OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar: offset++; break;
                    case OperandType.InlineVar: offset += 2; break;
                    case OperandType.InlineBrTarget:
                    case OperandType.InlineI:
                    case OperandType.InlineString:
                    case OperandType.ShortInlineR: offset += 4; break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR: offset += 8; break;
                    case OperandType.InlineSwitch: offset += checked(4 + 4 * BitConverter.ToInt32(il, offset)); break;
                    case OperandType.InlineType:
                    case OperandType.InlineField:
                    case OperandType.InlineMethod:
                    case OperandType.InlineTok:
                        yield return method.Module.ResolveMember(BitConverter.ToInt32(il, offset), ownerArgs, methodArgs);
                        offset += 4;
                        break;
                    default: throw new InvalidOperationException("Unreviewed IL operand " + Codes[value].OperandType + " in " + method);
                }
            }
        }

        private static class FixtureReader
        {
            internal static int Format(int value)
            {
                using var scope = new CaptionDependencyFixtureScope();
                return value.Echo<int>();
            }
        }
    }

    internal sealed class CaptionDependencyFixtureScope : IDisposable { public void Dispose() { } }

    internal static class CaptionDependencyFixtureExtensions
    {
        internal static T Echo<T>(this T value) { return value; }
    }
}
