using System.Runtime.Serialization;
using Microsoft.VisualStudio.Services.WebApi;

namespace WingetRedirector.Core.Ado;

[DataContract]
public sealed class BuildArtifactFileBlob : BaseSecuredObject
{
    [DataMember]
    public string? Id { get; set; }

    [DataMember]
    public long Size { get; set; }
}

[DataContract]
public sealed class BuildArtifactFile : BaseSecuredObject
{
    [DataMember]
    public BuildArtifactFileBlob? Blob { get; set; }

    [DataMember]
    public string? Path { get; set; }
}

[DataContract]
public sealed class BuildArtifactFiles
{
    [DataMember]
    public List<BuildArtifactFile>? Items { get; set; }
}
