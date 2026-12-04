import org.jetbrains.intellij.platform.gradle.TestFrameworkType

plugins {
    id("org.jetbrains.kotlin.jvm") version "2.4.21"
    id("org.jetbrains.intellij.platform") version "2.20.1"
}

group = "com.nocrunch"
version = providers.gradleProperty("pluginVersion").get()

kotlin {
    jvmToolchain(25)
}

repositories {
    mavenCentral()
    intellijPlatform {
        defaultRepositories()
    }
}

dependencies {
    intellijPlatform {
        // Build against the installed Rider; where there isn't one (CI), download the pinned `riderVersion`.
        val riderPath = providers.environmentVariable("RIDER_PATH").orElse(System.getProperty("user.home") + "/Applications/Rider.app").get()
        if (file(riderPath).exists()) local(riderPath) else rider(providers.gradleProperty("riderVersion"))
        // Rider's .NET run configurations implement an interface from this module (used to debug a test by name).
        bundledModule("intellij.rider.debugger.shared")
        // Split out of the core platform in 2026.3: DefaultDebugExecutor, XDebuggerManager, XLineBreakpoint.
        bundledModule("intellij.platform.debugger")
        testFramework(TestFrameworkType.Platform)
    }
    testImplementation("org.junit.jupiter:junit-jupiter:6.1.3")
    testImplementation(kotlin("test"))
    testRuntimeOnly("org.junit.platform:junit-platform-launcher:6.1.3")
    testImplementation("junit:junit:4.13.2")
}

intellijPlatform {
    pluginConfiguration {
        id = "com.nocrunch.rider"
        name = "No Crunch"
        version = project.version.toString()
        ideaVersion {
            sinceBuild = "262"
            untilBuild = provider { null }
        }
    }
    buildSearchableOptions = false
    instrumentCode = false
}

// ---- Bundle the .NET engine inside the plugin ----------------------------------------------------------
val engineProject = rootDir.resolve("../engine/NoCrunch.Engine/NoCrunch.Engine.csproj")
val engineOut = layout.buildDirectory.dir("engine")

val publishEngine by tasks.registering(Exec::class) {
    group = "build"
    description = "dotnet publish the No Crunch engine"
    inputs.dir(rootDir.resolve("../engine/NoCrunch.Engine")).withPropertyName("engineSources")
        .optional()
    outputs.dir(engineOut)
    commandLine("dotnet", "publish", engineProject.absolutePath, "-c", "Release", "-o", engineOut.get().asFile.absolutePath, "-nologo", "-v:q")
}

// Every sandbox (buildPlugin, runIde, tests) gets the engine; runIde uses its own prepareSandbox_runIde task.
tasks.withType<org.jetbrains.intellij.platform.gradle.tasks.PrepareSandboxTask>().configureEach {
    dependsOn(publishEngine)
    from(engineOut) {
        into(pluginName.map { "$it/engine" })
        exclude("**/bin/**", "**/obj/**")
    }
}

tasks.test {
    useJUnitPlatform()
    // Exclusion-rule cases shared with the engine's tests (see ExclusionRulesTest).
    val exclusionCases = rootDir.resolve("../testdata/exclusions.json")
    inputs.file(exclusionCases).withPropertyName("exclusionCases").withPathSensitivity(PathSensitivity.NONE)
    systemProperty("nocrunch.exclusionCases", exclusionCases.absolutePath)
}

// `./gradlew runIde -PopenSolution=/path/to/My.slnx` opens a solution in the sandbox IDE.
tasks.named<org.jetbrains.intellij.platform.gradle.tasks.RunIdeTask>("runIde") {
    providers.gradleProperty("openSolution").orNull?.let { args(listOf(it)) }
    // Hot reload: rebuilding (`./gradlew prepareSandbox_runIde`) swaps the plugin into the running sandbox.
    // runIde pins the plugin into the IDE's module graph (as "required" and via plugin.path), which stops it
    // being unloaded. It's already installed in the sandbox's plugins folder, so clear both.
    jvmArgumentProviders.add(CommandLineArgumentProvider { listOf("-Didea.required.plugins.id=", "-Dplugin.path=") })
}
