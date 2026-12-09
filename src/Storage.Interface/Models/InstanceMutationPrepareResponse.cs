using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Altinn.Platform.Storage.Interface.Models;

/// <summary>
/// Response body from preparing a mutation of one instance.
/// </summary>
public class InstanceMutationPrepareResponse
{
    /// <summary>
    /// Id of the prepared mutation, which a commit or a discard names.
    /// </summary>
    [JsonProperty(PropertyName = "id")]
    public Guid Id { get; set; }

    /// <summary>
    /// When the prepared mutation expires, after which it can no longer be committed.
    /// </summary>
    [JsonProperty(PropertyName = "expires")]
    public DateTime Expires { get; set; }

    /// <summary>
    /// The instance as it will be once the prepared mutation is committed, apart from the commit's process status.
    /// </summary>
    [JsonProperty(PropertyName = "instance")]
    public Instance? Instance { get; set; }

    /// <summary>
    /// Storage-generated ids for created data elements, in createDataElements request order. The sign document is
    /// not listed.
    /// </summary>
    [JsonProperty(PropertyName = "createdDataElementIds")]
    public List<string> CreatedDataElementIds { get; set; } = new List<string>();

    /// <summary>
    /// The content of the sign document, which is the instance's data element with the same id, when the prepare
    /// carried a sign.
    /// </summary>
    [JsonProperty(PropertyName = "signDocument")]
    public SignDocument? SignDocument { get; set; }
}
