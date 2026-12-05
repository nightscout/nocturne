package org.nightscoutfoundation.nocturne;

import static org.junit.jupiter.api.Assertions.*;

import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import java.util.List;
import java.util.Map;
import org.junit.jupiter.api.Test;
import org.nightscoutfoundation.nocturne.model.GlucoseDirection;
import org.nightscoutfoundation.nocturne.model.PaginatedResponseOfSensorGlucose;
import org.nightscoutfoundation.nocturne.model.SensorGlucose;
import org.nightscoutfoundation.nocturne.model.SetDisplayNameRequest;

// Copied into the generated project's tests by .github/workflows/sdk-publish.yml. Pins what the shared
// model adapter in templates/libraries/okhttp-gson/JSON.mustache does with a response.
public class SharedModelAdapterTest {
  static final String SG = "{\"id\":\"a\",\"mgdl\":120.5,\"direction\":\"SomethingNew\","
      + "\"additionalProperties\":{\"k\":\"v\"},"
      + "\"newString\":\"s\",\"newNumber\":3,\"newBool\":true,\"newArray\":[1,2],\"newObject\":{\"x\":1}}";

  @Test
  public void readsKnownAndKeepsUnknownFields() throws Exception {
    SensorGlucose sg = JSON.getGson().fromJson(SG, SensorGlucose.class);
    assertEquals("a", sg.getId());
    assertEquals(120.5, sg.getMgdl());
    assertEquals(GlucoseDirection.UNKNOWN_DEFAULT_OPEN_API, sg.getDirection());
    assertEquals("v", sg.getAdditionalProperties().get("k"));
    Map<String, Object> unknown = sg.getUnknownProperties();
    assertEquals(5, unknown.size());
    assertEquals("s", unknown.get("newString"));
    assertEquals(3, ((Number) unknown.get("newNumber")).intValue());
    assertEquals(Boolean.TRUE, unknown.get("newBool"));
    assertEquals(2, ((List<?>) unknown.get("newArray")).size());
    assertTrue(unknown.get("newObject") instanceof Map);
  }

  @Test
  public void writesUnknownFieldsBackAndKeepsRealAdditionalProperties() throws Exception {
    SensorGlucose sg = SensorGlucose.fromJson(SG);
    JsonObject out = JsonParser.parseString(sg.toJson()).getAsJsonObject();
    assertEquals("s", out.get("newString").getAsString());
    assertEquals(3, out.get("newNumber").getAsInt());
    assertTrue(out.get("newBool").getAsBoolean());
    assertEquals(2, out.getAsJsonArray("newArray").size());
    assertEquals(1, out.getAsJsonObject("newObject").get("x").getAsInt());
    assertEquals("v", out.getAsJsonObject("additionalProperties").get("k").getAsString());
    assertFalse(out.has("unknownProperties"));
  }

  @Test
  public void nestedModelsKeepTheirUnknownFields() throws Exception {
    PaginatedResponseOfSensorGlucose page = JSON.getGson().fromJson(
        "{\"surprise\":1,\"data\":[" + SG + "]}", PaginatedResponseOfSensorGlucose.class);
    assertEquals(1, ((Number) page.getUnknownProperties().get("surprise")).intValue());
    assertEquals("s", page.getData().get(0).getUnknownProperties().get("newString"));
  }

  @Test
  public void requiredFieldIsChecked() {
    assertThrows(IllegalArgumentException.class,
        () -> JSON.getGson().fromJson("{\"other\":1}", SetDisplayNameRequest.class));
    SetDisplayNameRequest ok = JSON.getGson().fromJson("{\"displayName\":\"f\",\"other\":1}", SetDisplayNameRequest.class);
    assertEquals("f", ok.getDisplayName());
    assertThrows(IllegalArgumentException.class,
        () -> SetDisplayNameRequest.validateJsonElement(JsonParser.parseString("{}")));
  }

  @Test
  public void requestWithoutUnknownFieldsSerializesPlainly() {
    SetDisplayNameRequest req = new SetDisplayNameRequest().displayName("f");
    assertEquals("{\"displayName\":\"f\"}", JSON.getGson().toJson(req));
  }

  @Test
  public void nullBodyReadsAsNull() {
    assertNull(JSON.getGson().fromJson("null", SensorGlucose.class));
  }
}
