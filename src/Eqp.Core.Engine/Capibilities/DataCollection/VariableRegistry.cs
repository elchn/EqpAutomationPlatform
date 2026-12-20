using System.Collections.Concurrent;
using Eqp.Core.Abstractions.DataCollection;

namespace Eqp.Core.Engine.Capibilities.DataCollection;

public sealed class VariableRegistry : IVariableRegistry
{
	private readonly ConcurrentDictionary<uint, VariableMetadata> _metadata = new();
	private readonly ConcurrentDictionary<uint, object> _values = new();

	public event Action<uint, object>? VariableValueChanged;

	public void Register(VariableMetadata metadata)
	{
		// E30 §4.2.1.2.4: SV / ECV / DVVAL 必须拥有全局唯一 VID，严禁跨类冲突
		if (!_metadata.TryAdd(metadata.Vid, metadata))
			throw new InvalidOperationException($"Duplicate VID '{metadata.Vid}' ({metadata.Name}) detected. VIDs must be globally unique across SV, ECV, and DVVAL.");

		_values[metadata.Vid] = metadata.DefaultValue;
	}

	public void UpdateValue(uint vid, object value)
	{
		if (!_metadata.ContainsKey(vid))
			throw new KeyNotFoundException($"VID '{vid}' is not registered.");

		_values[vid] = value;
		VariableValueChanged?.Invoke(vid, value);
	}

	public object GetValue(uint vid)
	{
		return _values.TryGetValue(vid, out var val)
			? val
			: throw new KeyNotFoundException($"VID '{vid}' has no initialized value.");
	}

	public bool TryGetMetadata(uint vid, out VariableMetadata metadata) =>
		_metadata.TryGetValue(vid, out metadata!);
}
