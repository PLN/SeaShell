using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using MessagePack;
using MessagePack.Resolvers;
using SeaShell.Ipc;
using Xunit;

namespace SeaShell.Engine.Tests;

/// <summary>
/// The hand-written messages against MessagePack's own serializer, which other versions use.
/// Fails when a property is added to one of these messages but not to <see cref="WireCodec"/>.
/// </summary>
public class WireCodecTests
{
	private static readonly MessagePackSerializerOptions Options =
		MessagePackSerializerOptions.Standard.WithResolver(StandardResolver.Instance);

	public static TheoryData<MessageType> Handled => new()
	{
		MessageType.PingRequest, MessageType.RunRequest, MessageType.RunResponse, MessageType.ScriptInit, MessageType.ScriptExit,
	};

	[Theory]
	[MemberData(nameof(Handled))]
	public void SameBytesAndSameMessage(MessageType tag)
	{
		var type = MessageTypeMap.GetClrType(tag);
		foreach (var filled in new[] { true, false })
		{
			var message = Create(type, filled);
			var expected = MessagePackSerializer.Serialize(type, message, Options);
			Assert.Equal(expected, WireCodec.TryWrite(message));
			Assert.Equal(Show(message), Show(WireCodec.TryRead(tag, expected)!));
		}
	}

	// A message from a version with fewer, or more, properties
	[Theory]
	[MemberData(nameof(Handled))]
	public void MissingAndUnknownProperties(MessageType tag)
	{
		var type = MessageTypeMap.GetClrType(tag);
		var all = MessagePackSerializer.Deserialize<Dictionary<string, object?>>(
			MessagePackSerializer.Serialize(type, Create(type, true), Options), Options);

		foreach (var missing in all.Keys)
		{
			var other = all.Where(p => p.Key != missing).ToDictionary(p => p.Key, p => p.Value);
			other["FromTheFuture"] = new object[] { 1, "x", new Dictionary<object, object> { ["a"] = 1 } };
			var bytes = MessagePackSerializer.Serialize(other, ContractlessStandardResolver.Options);
			Assert.Equal(Show(Create(type, true, missing)), Show(WireCodec.TryRead(tag, bytes)!));
		}
	}

	private static string Show(object message) => JsonSerializer.Serialize(message, message.GetType());

	private static object Create(Type type, bool filled, string? missing = null)
	{
		var constructor = type.GetConstructors().MaxBy(c => c.GetParameters().Length)!;
		return constructor.Invoke(constructor.GetParameters().Select(p =>
			p.Name != missing ? Value(p, filled)
			: p.HasDefaultValue ? p.DefaultValue
			: p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray());
	}

	private static object? Value(ParameterInfo p, bool filled) => p.ParameterType switch
	{
		var t when !t.IsValueType && !filled => null,
		var t when t == typeof(string) => $"é {p.Name}",
		var t when t == typeof(string[]) => new[] { "a", $"b {p.Name}" },
		var t when t == typeof(Dictionary<string, string>) => new Dictionary<string, string> { ["k"] = "v" },
		var t when t == typeof(int) => filled ? 70000 + p.Position : -p.Position,
		var t when t == typeof(byte) => (byte)200,
		var t when t == typeof(bool) => filled,
		_ => throw new NotSupportedException($"{p.Name}: {p.ParameterType}"),
	};
}
