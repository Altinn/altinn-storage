using System.Collections.Generic;
using Newtonsoft.Json;

namespace Altinn.Platform.Storage.Interface.Models;

/// <summary>
/// Request body for preparing a mutation of one instance: data writes, a sign, or both, that the caller makes now,
/// and that the app that owns the instance commits later with <see cref="InstanceMutationRequest.CommitPrepared"/>.
/// </summary>
public class InstanceMutationPrepareRequest
{
    /// <summary>
    /// Data elements to create, as in <see cref="InstanceMutationRequest.CreateDataElements"/>.
    /// </summary>
    [JsonProperty(PropertyName = "createDataElements")]
    public List<InstanceMutationCreateDataElement>? CreateDataElements { get; set; }

    /// <summary>
    /// Existing data elements to update, as in <see cref="InstanceMutationRequest.UpdateDataElements"/>.
    /// </summary>
    [JsonProperty(PropertyName = "updateDataElements")]
    public List<InstanceMutationUpdateDataElement>? UpdateDataElements { get; set; }

    /// <summary>
    /// Existing data elements to delete, as in <see cref="InstanceMutationRequest.DeleteDataElements"/>.
    /// </summary>
    [JsonProperty(PropertyName = "deleteDataElements")]
    public List<InstanceMutationDeleteDataElement>? DeleteDataElements { get; set; }

    /// <summary>
    /// DataValues entries to merge into the instance, as in <see cref="InstanceMutationRequest.DataValues"/>.
    /// </summary>
    [JsonProperty(PropertyName = "dataValues")]
    public Dictionary<string, string?>? DataValues { get; set; }

    /// <summary>
    /// PresentationTexts entries to merge into the instance, as in
    /// <see cref="InstanceMutationRequest.PresentationTexts"/>.
    /// </summary>
    [JsonProperty(PropertyName = "presentationTexts")]
    public Dictionary<string, string?>? PresentationTexts { get; set; }

    /// <summary>
    /// Optional sign by the caller, as the sign endpoint makes it. Storage hashes each listed data element as the
    /// prepared writes leave it.
    /// </summary>
    [JsonProperty(PropertyName = "sign")]
    public SignRequest? Sign { get; set; }
}
