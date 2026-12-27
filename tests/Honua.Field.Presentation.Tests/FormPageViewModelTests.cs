// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Presentation.Forms;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Presentation.Tests;

public class FormPageViewModelTests
{
    private static FormDefinition Form() => new()
    {
        FormId = "inspection",
        Name = "Inspection",
        Sections =
        [
            new FormSection
            {
                SectionId = "main",
                Label = "Main",
                Fields =
                [
                    new FormField { FieldId = "name", Label = "Name", Type = FormFieldType.Text, Required = true },
                    new FormField { FieldId = "hasDamage", Label = "Damage?", Type = FormFieldType.YesNo },
                    new FormField
                    {
                        FieldId = "notes",
                        Label = "Notes",
                        Type = FormFieldType.Text,
                        Required = true,
                        VisibilityRule = new FieldVisibilityRule
                        {
                            DependsOnFieldId = "hasDamage",
                            Operator = ComparisonOperator.Equals,
                            MatchValue = true,
                        },
                    },
                ],
            },
            new FormSection
            {
                SectionId = "items",
                Label = "Items",
                Repeatable = true,
                Fields = [new FormField { FieldId = "kind", Label = "Kind", Type = FormFieldType.Text, Required = true }],
            },
        ],
    };

    private static FormPageViewModel NewPage() =>
        new(FormSession.CreateForNewRecord(Form(), "r1"));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Durable_draft_editing_preserves_removed_evidence_files(bool canSaveDraft, bool canDeleteRemovedEvidence)
    {
        var page = new FormPageViewModel(FormSession.CreateForNewRecord(Form(), "r1"), canSaveDraft);

        Assert.Equal(canDeleteRemovedEvidence, page.CanDeleteRemovedEvidence);
    }

    [Fact]
    public void Page_exposes_scalar_fields_and_repeat_groups()
    {
        var page = NewPage();

        Assert.Equal("Inspection", page.Title);
        Assert.Equal(["name", "hasDamage", "notes"], page.Fields.Select(f => f.FieldId));
        Assert.Single(page.RepeatGroups);
        Assert.Equal("Items", page.RepeatGroups[0].Label);
    }

    [Fact]
    public void Editing_a_field_recomputes_dependent_visibility_live()
    {
        var page = NewPage();
        var notes = page.Fields.Single(f => f.FieldId == "notes");
        Assert.False(notes.IsVisible);

        page.Fields.Single(f => f.FieldId == "hasDamage").Value = true;

        Assert.True(notes.IsVisible);
    }

    [Fact]
    public void CanSubmit_tracks_validation_and_raises_change_notification()
    {
        var page = NewPage();
        var changes = new List<string?>();
        page.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        Assert.False(page.CanSubmit);

        page.Fields.Single(f => f.FieldId == "name").Value = "Bridge 7";

        Assert.True(page.CanSubmit);
        Assert.Contains(nameof(FormPageViewModel.CanSubmit), changes);
    }

    [Fact]
    public void Revealed_required_field_blocks_submit_until_filled()
    {
        var page = NewPage();
        page.Fields.Single(f => f.FieldId == "name").Value = "Bridge 7";
        Assert.True(page.CanSubmit);

        page.Fields.Single(f => f.FieldId == "hasDamage").Value = true; // reveals required 'notes'
        Assert.False(page.CanSubmit);
        Assert.True(page.Fields.Single(f => f.FieldId == "notes").HasError);

        page.Fields.Single(f => f.FieldId == "notes").Value = "cracked";
        Assert.True(page.CanSubmit);
    }

    [Fact]
    public void Submit_command_transitions_record_and_raises_event()
    {
        var page = NewPage();
        page.Fields.Single(f => f.FieldId == "name").Value = "Bridge 7";

        FieldRecord? submitted = null;
        page.SubmitSucceeded += (_, r) => submitted = r;

        page.SubmitCommand.Execute(null);

        Assert.True(page.IsSubmitted);
        Assert.NotNull(submitted);
        Assert.Equal(RecordStatus.Submitted, submitted!.Status);
    }

    [Fact]
    public void Failed_outbox_write_can_be_saved_as_a_draft_and_submitted_again()
    {
        var page = NewPage();
        page.Fields.Single(f => f.FieldId == "name").Value = "Bridge 7";
        page.SubmitCommand.Execute(null);

        page.RestoreDraftAfterSaveFailure();

        Assert.False(page.IsSubmitted);
        Assert.Null(page.Record.SubmittedAtUtc);
        FieldRecord? saved = null;
        page.DraftSaved += (_, record) => saved = record;
        page.SaveDraftCommand.Execute(null);
        Assert.Equal(RecordStatus.Draft, saved!.Status);
        page.SubmitCommand.Execute(null);
        Assert.Equal(RecordStatus.Submitted, page.Record.Status);
    }

    [Fact]
    public void Adding_a_repeat_row_then_filling_it_keeps_submit_consistent()
    {
        var page = NewPage();
        page.Fields.Single(f => f.FieldId == "name").Value = "Bridge 7";
        Assert.True(page.CanSubmit);

        var group = page.RepeatGroups[0];
        group.AddCommand.Execute(null); // adds a row with required 'kind' blank
        Assert.Single(group.Instances);
        Assert.False(page.CanSubmit);

        group.Instances[0].Fields.Single(f => f.FieldId == "kind").Value = "transformer";
        Assert.True(page.CanSubmit);

        group.Remove(group.Instances[0].InstanceId);
        Assert.Empty(group.Instances);
        Assert.True(page.CanSubmit);
    }

    [Fact]
    public void Repeat_group_reorder_delete_and_media_capture_preserve_stable_row_identities()
    {
        var form = new FormDefinition
        {
            FormId = "insp",
            Name = "Inspection",
            Sections =
            [
                new FormSection
                {
                    SectionId = "main",
                    Label = "Main",
                    Fields = [new FormField { FieldId = "title", Label = "Title", Type = FormFieldType.Text, Required = true }],
                },
                new FormSection
                {
                    SectionId = "defects",
                    Label = "Defects",
                    Repeatable = true,
                    Fields =
                    [
                        new FormField { FieldId = "kind", Label = "Kind", Type = FormFieldType.Text, Required = true },
                        new FormField { FieldId = "rowPhoto", Label = "Photo", Type = FormFieldType.Photo },
                    ],
                },
            ],
        };

        var page = new FormPageViewModel(FormSession.CreateForNewRecord(form, "r-vm-1"));
        var titleField = page.Fields.Single(f => f.FieldId == "title");
        titleField.Value = "Substation";
        Assert.Null(titleField.RepeatFieldId);
        Assert.Null(titleField.RepeatRowId);

        var group = page.RepeatGroups.Single();
        group.AddCommand.Execute(null);
        group.AddCommand.Execute(null);
        group.AddCommand.Execute(null);
        Assert.Equal(3, group.Instances.Count);

        var rowA = group.Instances[0];
        var rowB = group.Instances[1];
        var rowC = group.Instances[2];
        Assert.Equal("defects", rowA.SectionId);
        Assert.True(Guid.TryParse(rowA.RepeatRowId, out _));
        Assert.Equal(rowA.RepeatRowId, rowA.InstanceId);

        var photoAField = rowA.Fields.Single(f => f.FieldId == "rowPhoto");
        var photoCField = rowC.Fields.Single(f => f.FieldId == "rowPhoto");
        var kindAField = rowA.Fields.Single(f => f.FieldId == "kind");
        Assert.Equal("defects", photoAField.RepeatFieldId);
        Assert.Equal(rowA.RepeatRowId, photoAField.RepeatRowId);

        var attA = photoAField.CaptureMedia("/tmp/a.jpg", "image/jpeg");
        var attNonMediaA = kindAField.CaptureMedia("/tmp/note-scan.png", "image/png");
        var attC = photoCField.CaptureMedia("/tmp/c.jpg", "image/jpeg");

        Assert.Equal(rowA.RepeatRowId, attA.RepeatRowId);
        Assert.Equal(rowA.RepeatRowId, attNonMediaA.RepeatRowId);
        Assert.Equal(rowC.RepeatRowId, attC.RepeatRowId);

        var itemA = Assert.Single(photoAField.MediaItems);
        Assert.Equal("defects", itemA.RepeatFieldId);
        Assert.Equal(rowA.RepeatRowId, itemA.RepeatRowId);
        Assert.Equal(new Honua.Field.Core.Field.RepeatRowEvidenceKey("defects", rowA.RepeatRowId, "rowPhoto"), itemA.RepeatEvidenceKey);

        // Delete middle row B and move row C ahead of row A.
        group.Remove(rowB.RepeatRowId);
        Assert.Null(group.Find(rowB.RepeatRowId));
        Assert.Same(rowC, group.Find(rowC.RepeatRowId));

        Assert.False(group.Move(rowC.RepeatRowId, 1)); // already at index 1
        Assert.True(group.Move(rowC.RepeatRowId, 0));

        Assert.Equal([rowC.RepeatRowId, rowA.RepeatRowId], group.Instances.Select(i => i.RepeatRowId));
        Assert.Equal(rowC.RepeatRowId, Assert.Single(group.Instances[0].Fields.Single(f => f.FieldId == "rowPhoto").MediaItems).RepeatRowId);
        Assert.Equal(rowA.RepeatRowId, Assert.Single(group.Instances[1].Fields.Single(f => f.FieldId == "rowPhoto").MediaItems).RepeatRowId);
    }

    [Fact]
    public void Choice_SelectedChoice_maps_between_choice_object_and_stored_value()
    {
        var form = new FormDefinition
        {
            FormId = "f",
            Name = "f",
            Sections =
            [
                new FormSection
                {
                    SectionId = "s",
                    Label = "s",
                    Fields =
                    [
                        new FormField
                        {
                            FieldId = "status",
                            Label = "Status",
                            Type = FormFieldType.SingleChoice,
                            Required = true,
                            Choices =
                            [
                                new FieldChoice { Value = "new", Label = "New" },
                                new FieldChoice { Value = "done", Label = "Done" },
                            ],
                        },
                    ],
                },
            ],
        };
        var page = new FormPageViewModel(FormSession.CreateForNewRecord(form, "r1"));
        var status = page.Fields.Single(f => f.FieldId == "status");

        Assert.False(page.CanSubmit);
        status.SelectedChoice = status.Choices.Single(c => c.Value == "new");

        Assert.Equal("new", page.Record.Values["status"]); // stores the value string, not the object
        Assert.Equal("new", status.SelectedChoice!.Value);
        Assert.True(page.CanSubmit);                         // choice now validates
    }

    [Fact]
    public void Field_value_setter_raises_property_changed()
    {
        var page = NewPage();
        var name = page.Fields.Single(f => f.FieldId == "name");
        var raised = false;
        name.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(FieldViewModel.Value);

        name.Value = "X";

        Assert.True(raised);
        Assert.Equal("X", name.Value);
    }

    [Fact]
    public void Cascading_select_surfaces_filtered_choices_through_the_view_model()
    {
        var form = new FormDefinition
        {
            FormId = "geo",
            Name = "Geo",
            Sections =
            [
                new FormSection
                {
                    SectionId = "s",
                    Label = "s",
                    Fields =
                    [
                        new FormField
                        {
                            FieldId = "country",
                            Label = "Country",
                            Type = FormFieldType.SingleChoice,
                            Choices =
                            [
                                new FieldChoice { Value = "us", Label = "US" },
                                new FieldChoice { Value = "ca", Label = "Canada" },
                            ],
                        },
                        new FormField
                        {
                            FieldId = "region",
                            Label = "Region",
                            Type = FormFieldType.SingleChoice,
                            Choices =
                            [
                                new FieldChoice { Value = "wa", Label = "Washington", ParentValue = "us" },
                                new FieldChoice { Value = "bc", Label = "BC", ParentValue = "ca" },
                            ],
                        },
                    ],
                },
            ],
        };

        var session = FormSession.CreateForNewRecord(
            form, "r1", cascadeRules: [new Honua.Field.Core.Field.Forms.Cascade.ChoiceCascadeRule("region", "country")]);
        var page = new FormPageViewModel(session);
        var region = page.Fields.Single(f => f.FieldId == "region");

        // No country yet -> dependent select offers nothing.
        Assert.Empty(region.Choices);

        page.Fields.Single(f => f.FieldId == "country").Value = "us";

        Assert.Equal(["wa"], region.Choices.Select(c => c.Value));
    }

    [Fact]
    public void ErrorSummary_names_missing_scalar_and_repeat_fields()
    {
        var page = NewPage();
        Assert.Equal("1 field needs attention: Name.", page.ErrorSummary);

        page.Fields.Single(f => f.FieldId == "hasDamage").Value = true;
        Assert.Equal("2 fields need attention: Name, Notes.", page.ErrorSummary);

        page.RepeatGroups[0].AddCommand.Execute(null);
        Assert.Equal("3 fields need attention: Name, Notes, Items 1 Kind.", page.ErrorSummary);
    }

    [Fact]
    public void TrySubmit_raises_ValidationFailed_with_field_labels_when_invalid()
    {
        var page = NewPage();
        string? announced = null;
        page.ValidationFailed += (_, message) => announced = message;

        Assert.False(page.TrySubmit());
        Assert.NotNull(announced);
        Assert.StartsWith("Cannot submit.", announced, StringComparison.Ordinal);
        Assert.Contains("Name:", announced, StringComparison.Ordinal);
        Assert.Equal(announced, page.ValidationAnnouncement);

        page.Fields.Single(f => f.FieldId == "name").Value = "Bridge 7";
        Assert.Equal(string.Empty, page.ErrorSummary);
        Assert.Equal(string.Empty, page.ValidationAnnouncement);
        announced = null;

        Assert.True(page.TrySubmit());
        Assert.Null(announced);
    }

    [Fact]
    public void ErrorSummary_counts_distinct_fields_when_one_field_has_multiple_errors()
    {
        var form = new FormDefinition
        {
            FormId = "code-form",
            Name = "Code Form",
            Sections =
            [
                new FormSection
                {
                    SectionId = "main",
                    Label = "Main",
                    Fields =
                    [
                        new FormField
                        {
                            FieldId = "code",
                            Label = "Code",
                            Type = FormFieldType.Text,
                            Required = true,
                            Validation = new FieldValidationRule
                            {
                                MinLength = 5,
                                RegexPattern = "^[A-Z]+$",
                            },
                        },
                    ],
                },
            ],
        };

        var page = new FormPageViewModel(FormSession.CreateForNewRecord(form, "r-code"));
        page.Fields.Single(f => f.FieldId == "code").Value = "12";

        Assert.False(page.CanSubmit);
        Assert.Equal("1 field needs attention: Code.", page.ErrorSummary);
    }

    [Theory]
    [InlineData("items[-1].kind", "items[-1].kind")]
    [InlineData("items[+0].kind", "items[+0].kind")]
    [InlineData("items[ 0 ].kind", "items[ 0 ].kind")]
    [InlineData("items[1,000].kind", "items[1,000].kind")]
    [InlineData("items[0].kind", "Items 1 Kind")]
    public void ResolveErrorLabel_rejects_negative_or_locale_formatted_repeat_indices(string fieldId, string expected)
    {
        var page = NewPage();
        page.RepeatGroups[0].AddCommand.Execute(null);

        Assert.Equal(expected, page.ResolveErrorLabel(fieldId));
    }

    [Fact]
    public void RequestValidationAnnouncement_raises_ValidationFailed_only_when_invalid_and_preserves_SubmitCommand_gating()
    {
        var page = NewPage();
        var announcements = new List<string>();
        page.ValidationFailed += (_, message) => announcements.Add(message);

        Assert.False(page.SubmitCommand.CanExecute(null));
        page.RequestValidationAnnouncement();
        Assert.Single(announcements);
        Assert.Equal(page.ValidationAnnouncement, announcements[0]);
        Assert.False(page.IsSubmitted);

        page.Fields.Single(f => f.FieldId == "name").Value = "Bridge 7";
        Assert.True(page.SubmitCommand.CanExecute(null));
        page.RequestValidationAnnouncement();
        Assert.Single(announcements);
        Assert.False(page.IsSubmitted);
    }
}
