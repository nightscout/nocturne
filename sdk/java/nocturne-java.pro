# R8 and ProGuard rules for consumers of nocturne-java, shipped in the jar's META-INF/proguard/.
# Gson reads and writes the models reflectively, through JSON.ModelTypeAdapterFactory. Keeping the
# members of every model the app uses, and no model it does not, lets a shrinker drop the rest of the
# API's models. A blanket -keep of the model package keeps all of them.
-keepclassmembers class org.nightscoutfoundation.nocturne.model.** {
    <fields>;
    <init>();
}
-keepattributes Signature,RuntimeVisibleAnnotations,AnnotationDefault,InnerClasses,EnclosingMethod
-dontwarn org.openapitools.jackson.nullable.**
