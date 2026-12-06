// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using System.Windows.Input;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Presentation.Mvvm;

namespace Honua.Field.Presentation.Forms;

/// <summary>View-model for one captured row of a repeatable section.</summary>
public sealed class RepeatInstanceViewModel : ObservableObject
{
    internal RepeatInstanceViewModel(RepeatInstance instance, Action onChanged)
    {
        SectionId = instance.SectionId;
        RepeatRowId = instance.RepeatRowId;
        Fields = instance.Fields
            .Select(state => new FieldViewModel(instance, state.FieldId, onChanged))
            .ToList();
    }

    /// <summary>Repeatable section identifier that owns this row.</summary>
    public string SectionId { get; }

    /// <summary>Stable durable row identifier preserved across reorders, deletes, and reopen.</summary>
    public string RepeatRowId { get; }

    /// <summary>Stable row identifier (mirrors <see cref="RepeatRowId"/>).</summary>
    public string InstanceId => RepeatRowId;

    /// <summary>Field view-models for the row.</summary>
    public IReadOnlyList<FieldViewModel> Fields { get; }

    /// <summary>Refreshes every field in the row.</summary>
    public void Refresh()
    {
        foreach (var field in Fields)
        {
            field.Refresh();
        }
    }
}

/// <summary>
/// View-model for a repeatable section on a capture screen: the list of captured
/// rows plus add/remove/reorder operations.
/// </summary>
public sealed class RepeatGroupViewModel : ObservableObject
{
    private readonly RepeatGroup _group;
    private readonly Action _onChanged;

    internal RepeatGroupViewModel(RepeatGroup group, Action onChanged)
    {
        _group = group;
        _onChanged = onChanged;
        Instances = new ObservableCollection<RepeatInstanceViewModel>(
            group.Instances.Select(i => new RepeatInstanceViewModel(i, onChanged)));
        AddCommand = new RelayCommand(Add);
    }

    /// <summary>Section label.</summary>
    public string Label => _group.Label;

    /// <summary>Section identifier.</summary>
    public string SectionId => _group.SectionId;

    /// <summary>Captured rows.</summary>
    public ObservableCollection<RepeatInstanceViewModel> Instances { get; }

    /// <summary>Adds a new, empty row.</summary>
    public ICommand AddCommand { get; }

    /// <summary>Finds a row view-model by its stable <see cref="RepeatInstanceViewModel.RepeatRowId"/>.</summary>
    /// <param name="instanceId">Stable row identifier.</param>
    /// <returns>The matching row view-model, or <see langword="null"/>.</returns>
    public RepeatInstanceViewModel? Find(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        return Instances.FirstOrDefault(i => string.Equals(i.RepeatRowId, instanceId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Moves a row to <paramref name="targetIndex"/> without altering its stable
    /// <see cref="RepeatInstanceViewModel.RepeatRowId"/> or attached media.
    /// </summary>
    /// <param name="instanceId">Stable row identifier.</param>
    /// <param name="targetIndex">Zero-based destination index.</param>
    /// <returns><see langword="true"/> if the row moved.</returns>
    public bool Move(string instanceId, int targetIndex)
    {
        if (!_group.MoveInstance(instanceId, targetIndex))
        {
            return false;
        }

        var vm = Find(instanceId);
        if (vm is not null)
        {
            var currentIndex = Instances.IndexOf(vm);
            if (currentIndex >= 0 && currentIndex != targetIndex)
            {
                Instances.Move(currentIndex, targetIndex);
            }
        }

        _onChanged();
        return true;
    }

    /// <summary>Removes a row.</summary>
    /// <param name="instanceId">Row identifier.</param>
    public void Remove(string instanceId)
    {
        if (_group.RemoveInstance(instanceId))
        {
            var vm = Find(instanceId);
            if (vm is not null)
            {
                Instances.Remove(vm);
            }

            _onChanged();
        }
    }

    private void Add()
    {
        var instance = _group.AddInstance();
        Instances.Add(new RepeatInstanceViewModel(instance, _onChanged));
        _onChanged();
    }

    /// <summary>Refreshes every row's fields.</summary>
    public void Refresh()
    {
        foreach (var instance in Instances)
        {
            instance.Refresh();
        }
    }
}
