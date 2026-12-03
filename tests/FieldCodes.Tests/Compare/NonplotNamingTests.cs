using System.Collections.Generic;
using FieldCodes.Compare;

namespace FieldCodes.Tests;

/// <summary>
/// Nonplot layer naming: a suppressed object keeps its layer structure but swaps a designation
/// (FDEMO -> NONPLOT by default) or, failing that, gets the suffix. The replaced/suffixed layer is
/// created no-plot by the CAD side and the object's original layer is recorded for restore.
/// </summary>
public sealed class NonplotNamingTests
{
    private static NonplotLayerNames Names() => new NonplotLayerNames(); // ctor: Suffix "-NP", Replace FDEMO->NONPLOT

    [Fact]
    public void FdemoIsReplacedWithNonplotKeepingTheRestOfTheName()
    {
        Assert.Equal("V-UTIL-NONPLOT-E", Names().For("V-UTIL-FDEMO-E", "PMX-COMP-NP-POINT"));
    }

    [Fact]
    public void FdemoReplacementIsCaseInsensitive()
    {
        Assert.Equal("V-NONPLOT-X", Names().For("V-fdemo-X", "fixed"));
    }

    [Fact]
    public void ALayerWithoutADesignationGetsTheSuffix()
    {
        Assert.Equal("V-UTIL-POWR-POLE-NP", Names().For("V-UTIL-POWR-POLE", "PMX-COMP-NP-POINT"));
    }

    [Fact]
    public void TheAppendedSuffixIsConfigurable()
    {
        var n = Names();
        n.Suffix = "-NONPLOT";
        Assert.Equal("V-UTIL-POWR-POLE-NONPLOT", n.For("V-UTIL-POWR-POLE", "PMX-COMP-NP-POINT"));
    }

    [Fact]
    public void AReplacementIsTheNonplotNameAndTheSuffixIsNotAlsoAppended()
    {
        var n = Names();
        n.Suffix = "-NONPLOT";
        Assert.Equal("V-UTIL-NONPLOT", n.For("V-UTIL-FDEMO", "fixed"));
    }

    [Fact]
    public void FixedModeUsesTheFixedNameAndIgnoresReplacement()
    {
        var n = Names();
        n.Mode = NonplotLayerNames.ModeFixed;
        Assert.Equal("PMX-COMP-NP-POINT", n.For("V-UTIL-FDEMO-E", "PMX-COMP-NP-POINT"));
    }

    [Fact]
    public void ReplacementsAreConfigurableNotHardcoded()
    {
        var n = Names();
        n.Replace = new List<LayerNameReplacement>
        {
            new LayerNameReplacement { From = "DEMO", To = "NP" }
        };
        Assert.Equal("V-NP-E", n.For("V-DEMO-E", "fixed"));
        // and a layer with no configured token still takes the suffix
        Assert.Equal("V-CURB-E-NP", n.For("V-CURB-E", "fixed"));
    }
}
